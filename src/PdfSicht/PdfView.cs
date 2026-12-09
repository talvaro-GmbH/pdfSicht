using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PdfSicht.Pdfium;

namespace PdfSicht;

public enum ZoomMode
{
    Custom,
    FitWidth,
    FitPage,
}

/// <summary>
/// Continuous, vertically scrolling page view. Only pages near the viewport get visuals and
/// bitmaps; rendering happens on the PDFium thread. Layout is computed in device pixels so
/// that rendered bitmaps map 1:1 onto screen pixels (sharp text at any DPI).
/// </summary>
public sealed class PdfView : UserControl
{
    public const double MinZoom = 0.1;
    public const double MaxZoom = 8.0;

    private const double PointsToDip = 96.0 / 72.0;
    private const double PageGapDip = 10;
    private const double MarginDip = 12;
    /// <summary>Max. pixels of a full-page bitmap. Larger pages get a lower-resolution base plus a sharp detail tile.</summary>
    private const double BaseBitmapPixelBudget = 8_000_000;

    private readonly ScrollViewer _scroll;
    private readonly Canvas _canvas;
    private readonly DispatcherTimer _deferredTimer;
    private readonly Dictionary<int, PageVisual> _visuals = new();

    private PdfiumDocument? _doc;
    private int _generation;
    private double _zoom = 1.0;
    private ZoomMode _zoomMode = ZoomMode.FitWidth;
    private int _rotation; // clockwise quarter turns
    private double _dpi = 1.0; // device pixels per DIP

    // Layout in device pixels
    private int[] _pageW = Array.Empty<int>();
    private int[] _pageH = Array.Empty<int>();
    private double[] _pageTop = Array.Empty<double>();
    private double[] _pageLeft = Array.Empty<double>();
    private double _extentWpx;
    private double _extentHpx;
    private double _marginPx;

    private int _relayoutDepth; // ScrollChanged events raised during Relayout are intermediate states
    private bool _isPanning;
    private Point _panStart;
    private double _panStartH, _panStartV;

    public PdfView()
    {
        Focusable = false;
        _canvas = new Canvas
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = Brushes.Transparent, // hit-testable for panning
        };
        _scroll = new ScrollViewer
        {
            Content = _canvas,
            VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Focusable = true,
            FocusVisualStyle = null,
            CanContentScroll = false,
            PanningMode = PanningMode.Both,
        };
        Content = _scroll;

        _deferredTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
        _deferredTimer.Tick += (_, _) =>
        {
            _deferredTimer.Stop();
            UpdateVisuals(renderStale: true);
        };

        _scroll.ScrollChanged += OnScrollChanged;
        _scroll.PreviewMouseWheel += OnPreviewMouseWheel;
        _scroll.PreviewKeyDown += OnPreviewKeyDown;
        _canvas.MouseLeftButtonDown += OnPanStart;
        _canvas.MouseMove += OnPanMove;
        _canvas.MouseLeftButtonUp += OnPanEnd;
        _canvas.LostMouseCapture += (_, _) => EndPan();

        Loaded += (_, _) =>
        {
            _dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            Relayout(null);
        };
    }

    /// <summary>Raised when the current page, page count or zoom changes.</summary>
    public event EventHandler? StateChanged;

    public int PageCount => _doc?.PageCount ?? 0;
    public int CurrentPage { get; private set; } // 0-based
    public double Zoom => _zoom;
    public ZoomMode ZoomMode => _zoomMode;
    public int Rotation => _rotation;
    internal PdfiumDocument? Document => _doc;

    public void FocusView() => _scroll.Focus();

    /// <summary>
    /// Shows a document. The previous document is disposed (on the PDFium thread).
    /// With <paramref name="keepPosition"/> the scroll position, zoom and rotation are kept
    /// (used for automatic reloading) and old bitmaps stay visible until replaced.
    /// </summary>
    internal void SetDocument(PdfiumDocument? doc, bool keepPosition)
    {
        var anchor = keepPosition && _doc != null ? CaptureAnchor(new Point(0, 0)) : null;
        _dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var old = _doc;
        _doc = doc;
        _generation++;

        foreach (var v in _visuals.Values) v.CancelAll();
        if (!keepPosition)
        {
            ClearVisuals();
            _rotation = 0;
            _zoomMode = ZoomMode.FitWidth;
        }
        else
        {
            // Drop visuals of pages that no longer exist.
            foreach (var index in _visuals.Keys.Where(i => doc == null || i >= doc.PageCount).ToList())
                RemoveVisual(index);
            // Detail tiles show the old content at full resolution: drop them (the old base
            // bitmap stays as placeholder until the new one is rendered).
            foreach (var v in _visuals.Values)
            {
                v.ShownDetail = null;
                v.Detail.Source = null;
                v.Detail.Visibility = Visibility.Collapsed;
            }
        }

        if (old != null) PdfiumThread.Post(old.Dispose);

        if (!keepPosition)
        {
            _scroll.ScrollToHorizontalOffset(0);
            _scroll.ScrollToVerticalOffset(0);
        }
        Relayout(anchor);
        UpdateVisuals(renderStale: true);
    }

    // ------------------------------------------------------------------ public commands

    public void SetZoom(double zoom, Point? anchorInViewport = null)
    {
        bool leavingFitMode = _zoomMode != ZoomMode.Custom;
        _zoomMode = ZoomMode.Custom;
        ApplyZoom(zoom, anchorInViewport ?? ViewportCenter(), force: leavingFitMode);
    }

    public void SetZoomMode(ZoomMode mode)
    {
        _zoomMode = mode;
        Relayout(CaptureAnchor(new Point(_scroll.ViewportWidth / 2, 0)));
        UpdateVisuals(renderStale: false);
        ScheduleDeferred();
    }

    public void ZoomBy(double factor, Point? anchorInViewport = null) => SetZoom(_zoom * factor, anchorInViewport);

    /// <summary>Steps to the next/previous "nice" zoom level.</summary>
    public void ZoomStep(bool zoomIn)
    {
        double[] levels = { 0.1, 0.25, 0.33, 0.5, 0.67, 0.75, 0.9, 1.0, 1.1, 1.25, 1.5, 1.75, 2.0, 2.5, 3.0, 4.0, 5.0, 6.0, 8.0 };
        double next = zoomIn
            ? levels.FirstOrDefault(l => l > _zoom * 1.001, MaxZoom)
            : levels.LastOrDefault(l => l < _zoom * 0.999, MinZoom);
        SetZoom(next);
    }

    public void Rotate(bool clockwise)
    {
        if (_doc == null) return;
        var anchor = CaptureAnchor(new Point(_scroll.ViewportWidth / 2, 0));
        _rotation = (_rotation + (clockwise ? 1 : 3)) & 3;
        Relayout(anchor);
        UpdateVisuals(renderStale: true);
    }

    public void GoToPage(int index)
    {
        if (_doc == null || _pageTop.Length == 0) return;
        index = Math.Clamp(index, 0, _pageTop.Length - 1);
        SetCurrentPage(index); // first, so the "keep fully visible current page" rule keeps it
        _scroll.ScrollToVerticalOffset(Math.Max(0, (_pageTop[index] - _marginPx) / _dpi));
        _scroll.UpdateLayout(); // apply now, so a following zoom/rotate anchors on the new position
    }

    public void GoToStart()
    {
        if (_doc == null) return;
        SetCurrentPage(0);
        _scroll.ScrollToTop();
        _scroll.ScrollToLeftEnd();
        _scroll.UpdateLayout();
    }

    public void GoToEnd()
    {
        if (_doc == null || _pageTop.Length == 0) return;
        SetCurrentPage(_pageTop.Length - 1);
        _scroll.ScrollToBottom();
        _scroll.UpdateLayout();
    }

    public void NextPage() => GoToPage(CurrentPage + 1);
    public void PreviousPage() => GoToPage(CurrentPage - 1);

    // ------------------------------------------------------------------ layout

    private Point ViewportCenter() => new(_scroll.ViewportWidth / 2, _scroll.ViewportHeight / 2);

    private void ApplyZoom(double zoom, Point anchorInViewport, bool force)
    {
        zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        if (!force && Math.Abs(zoom - _zoom) < 1e-9) return;
        var anchor = CaptureAnchor(anchorInViewport);
        _zoom = zoom;
        Relayout(anchor);
        UpdateVisuals(renderStale: false); // positions now, re-render after a short pause
        ScheduleDeferred();
    }

    private sealed record Anchor(int Page, double FracX, double FracY, Point ViewportPoint);

    /// <summary>Remembers which document point lies under a viewport point.</summary>
    private Anchor? CaptureAnchor(Point viewportPoint)
    {
        if (_doc == null || _pageTop.Length == 0) return null;
        double docX = (_scroll.HorizontalOffset + viewportPoint.X) * _dpi;
        double docY = (_scroll.VerticalOffset + viewportPoint.Y) * _dpi;
        int i = FindPageAt(docY);
        double fy = (docY - _pageTop[i]) / _pageH[i];
        double fx = (docX - _pageLeft[i]) / _pageW[i];
        return new Anchor(i, fx, fy, viewportPoint);
    }

    private void RestoreAnchor(Anchor anchor)
    {
        int i = Math.Clamp(anchor.Page, 0, _pageTop.Length - 1);
        double docX = _pageLeft[i] + anchor.FracX * _pageW[i];
        double docY = _pageTop[i] + anchor.FracY * _pageH[i];
        _scroll.ScrollToHorizontalOffset(Math.Max(0, docX / _dpi - anchor.ViewportPoint.X));
        _scroll.ScrollToVerticalOffset(Math.Max(0, docY / _dpi - anchor.ViewportPoint.Y));
    }

    private Size RotatedPageSize(int i)
    {
        var s = _doc!.GetPageSize(i);
        return (_rotation & 1) == 1 ? new Size(s.Height, s.Width) : s;
    }

    private double ViewportWidthDip => _scroll.ViewportWidth > 0 ? _scroll.ViewportWidth : Math.Max(0, _scroll.ActualWidth - SystemParameters.VerticalScrollBarWidth);
    private double ViewportHeightDip => _scroll.ViewportHeight > 0 ? _scroll.ViewportHeight : _scroll.ActualHeight;

    private double ComputeFitZoom(ZoomMode mode)
    {
        var doc = _doc!;
        double availW = ViewportWidthDip - 2 * MarginDip;
        double availH = ViewportHeightDip - 2 * MarginDip;
        if (availW <= 1 || availH <= 1) return _zoom;

        double maxW = 0;
        for (int i = 0; i < doc.PageCount; i++) maxW = Math.Max(maxW, RotatedPageSize(i).Width);
        double fitW = availW / (maxW * PointsToDip);
        if (mode == ZoomMode.FitWidth) return fitW;

        var cur = RotatedPageSize(Math.Clamp(CurrentPage, 0, doc.PageCount - 1));
        double fitH = availH / (cur.Height * PointsToDip);
        return Math.Min(availW / (cur.Width * PointsToDip), fitH);
    }

    /// <summary>Recomputes page geometry for the current zoom/rotation/DPI and restores the anchor.</summary>
    private void Relayout(Anchor? anchor)
    {
        if (_doc == null || _doc.PageCount == 0)
        {
            _pageW = Array.Empty<int>(); _pageH = Array.Empty<int>();
            _pageTop = Array.Empty<double>(); _pageLeft = Array.Empty<double>();
            _canvas.Width = 0; _canvas.Height = 0;
            RaiseStateChanged();
            return;
        }

        if (_zoomMode != ZoomMode.Custom)
        {
            // Truncate a little so rounding can never make the page wider than the viewport.
            _zoom = Math.Clamp(Math.Floor(ComputeFitZoom(_zoomMode) * 1000) / 1000, MinZoom, MaxZoom);
        }

        int n = _doc.PageCount;
        if (_pageW.Length != n)
        {
            _pageW = new int[n]; _pageH = new int[n];
            _pageTop = new double[n]; _pageLeft = new double[n];
        }

        double pxPerPoint = _zoom * PointsToDip * _dpi;
        double gap = Math.Round(PageGapDip * _dpi);
        _marginPx = Math.Round(MarginDip * _dpi);

        double y = _marginPx, maxW = 0;
        for (int i = 0; i < n; i++)
        {
            var s = RotatedPageSize(i);
            int w = (int)Math.Max(1, Math.Round(s.Width * pxPerPoint));
            int h = (int)Math.Max(1, Math.Round(s.Height * pxPerPoint));
            _pageW[i] = w; _pageH[i] = h;
            _pageTop[i] = y;
            y += h + gap;
            maxW = Math.Max(maxW, w);
        }
        _extentHpx = y - gap + _marginPx;
        double viewportWpx = Math.Floor(ViewportWidthDip * _dpi);
        // In fit modes the side margins may shrink by a pixel or two (rounding) instead of
        // causing a horizontal scrollbar.
        _extentWpx = Math.Max(_zoomMode == ZoomMode.Custom ? maxW + 2 * _marginPx : maxW, viewportWpx);
        for (int i = 0; i < n; i++)
            _pageLeft[i] = Math.Floor((_extentWpx - _pageW[i]) / 2);

        _canvas.Width = _extentWpx / _dpi;
        _canvas.Height = _extentHpx / _dpi;

        foreach (var (index, v) in _visuals) PositionVisual(index, v);

        if (anchor != null)
        {
            _relayoutDepth++;
            try
            {
                _scroll.UpdateLayout(); // make the new extent known to the ScrollViewer
                RestoreAnchor(anchor);
                _scroll.UpdateLayout(); // apply the (otherwise deferred) new offsets right away
            }
            finally
            {
                _relayoutDepth--;
            }
        }
        RaiseStateChanged();
    }

    private int FindPageAt(double docYpx)
    {
        int lo = 0, hi = _pageTop.Length - 1;
        if (hi < 0) return 0;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (_pageTop[mid] <= docYpx) lo = mid; else hi = mid - 1;
        }
        return lo;
    }

    // ------------------------------------------------------------------ visuals & rendering

    private sealed class PageVisual
    {
        public readonly Canvas Root = new() { Background = Brushes.White, ClipToBounds = true, SnapsToDevicePixels = true };
        public readonly Image Base = new() { Stretch = Stretch.Fill };
        public readonly Image Detail = new() { Stretch = Stretch.Fill, Visibility = Visibility.Collapsed };

        public BaseKey? ShownBase;
        public BaseKey? PendingBase;
        public CancellationTokenSource? BaseCts;

        public DetailKey? ShownDetail;
        public DetailKey? PendingDetail;
        public CancellationTokenSource? DetailCts;

        public PageVisual()
        {
            RenderOptions.SetBitmapScalingMode(Base, BitmapScalingMode.HighQuality);
            RenderOptions.SetBitmapScalingMode(Detail, BitmapScalingMode.HighQuality);
            Root.Children.Add(Base);
            Root.Children.Add(Detail);
        }

        public void CancelAll()
        {
            BaseCts?.Cancel(); BaseCts = null; PendingBase = null;
            DetailCts?.Cancel(); DetailCts = null; PendingDetail = null;
        }
    }

    private readonly record struct BaseKey(int Generation, int Rotation, int Width, int Height);

    private readonly record struct DetailKey(int Generation, int Rotation, int FullWidth, int FullHeight, Int32Rect Region)
    {
        public bool Covers(Int32Rect r) =>
            r.X >= Region.X && r.Y >= Region.Y &&
            r.X + r.Width <= Region.X + Region.Width && r.Y + r.Height <= Region.Y + Region.Height;
    }

    private void PositionVisual(int index, PageVisual v)
    {
        double w = _pageW[index] / _dpi, h = _pageH[index] / _dpi;
        Canvas.SetLeft(v.Root, _pageLeft[index] / _dpi);
        Canvas.SetTop(v.Root, _pageTop[index] / _dpi);
        v.Root.Width = w; v.Root.Height = h;
        v.Base.Width = w; v.Base.Height = h;

        if (v.ShownDetail is { } d && (d.FullWidth != _pageW[index] || d.FullHeight != _pageH[index] || d.Rotation != _rotation))
        {
            // Old detail tile no longer matches the geometry: hide it, the base bitmap is stretched meanwhile.
            v.Detail.Visibility = Visibility.Collapsed;
            v.Detail.Source = null;
            v.ShownDetail = null;
        }
    }

    private void ClearVisuals()
    {
        foreach (var v in _visuals.Values) v.CancelAll();
        _visuals.Clear();
        _canvas.Children.Clear();
    }

    private void RemoveVisual(int index)
    {
        if (_visuals.Remove(index, out var v))
        {
            v.CancelAll();
            _canvas.Children.Remove(v.Root);
        }
    }

    private void ScheduleDeferred()
    {
        _deferredTimer.Stop();
        _deferredTimer.Start();
    }

    /// <summary>
    /// Creates visuals for pages near the viewport, drops far-away ones and requests renders.
    /// </summary>
    /// <param name="renderStale">Re-render pages whose bitmap has the wrong size (after zoom). New pages always render immediately.</param>
    private void UpdateVisuals(bool renderStale)
    {
        if (_doc == null || _pageTop.Length == 0)
        {
            ClearVisuals();
            return;
        }

        double vTop = _scroll.VerticalOffset * _dpi;
        double vH = Math.Max(1, ViewportHeightDip * _dpi);
        double vBottom = vTop + vH;

        int keepFirst = FindPageAt(vTop - 2 * vH), keepLast = FindPageAt(vBottom + 2 * vH);
        int wantFirst = FindPageAt(vTop - 0.5 * vH), wantLast = FindPageAt(vBottom + 0.5 * vH);

        foreach (var index in _visuals.Keys.Where(i => i < keepFirst || i > keepLast).ToList())
            RemoveVisual(index);

        // Visible pages first so they render first.
        int visFirst = FindPageAt(vTop), visLast = FindPageAt(vBottom);
        var order = Enumerable.Range(visFirst, visLast - visFirst + 1)
            .Concat(Enumerable.Range(wantFirst, wantLast - wantFirst + 1).Where(i => i < visFirst || i > visLast));

        bool needDeferred = false;
        foreach (int i in order)
        {
            if (!_visuals.TryGetValue(i, out var v))
            {
                v = new PageVisual();
                _visuals[i] = v;
                _canvas.Children.Add(v.Root);
                PositionVisual(i, v);
            }

            var key = ComputeBaseKey(i);
            if (v.ShownBase != key && v.PendingBase != key)
            {
                if (v.ShownBase == null || renderStale) RequestBase(i, v, key);
                else needDeferred = true;
            }

            if (i >= visFirst && i <= visLast)
                needDeferred |= !UpdateDetail(i, v, renderNow: renderStale);
        }

        if (needDeferred) ScheduleDeferred();
        UpdateCurrentPage(vTop, vBottom, visFirst, visLast);
    }

    private BaseKey ComputeBaseKey(int i)
    {
        double w = _pageW[i], h = _pageH[i];
        double pixels = w * h;
        if (pixels > BaseBitmapPixelBudget)
        {
            double k = Math.Sqrt(BaseBitmapPixelBudget / pixels);
            w = Math.Max(1, Math.Floor(w * k));
            h = Math.Max(1, Math.Floor(h * k));
        }
        return new BaseKey(_generation, _rotation, (int)w, (int)h);
    }

    private void RequestBase(int index, PageVisual v, BaseKey key)
    {
        v.BaseCts?.Cancel();
        var cts = new CancellationTokenSource();
        v.BaseCts = cts;
        v.PendingBase = key;

        var doc = _doc!;
        var token = cts.Token;
        PdfiumThread.Post(() =>
        {
            if (token.IsCancellationRequested) return;
            BitmapSource? bmp = null;
            try { bmp = doc.Render(index, key.Width, key.Height, new Int32Rect(0, 0, key.Width, key.Height), key.Rotation); }
            catch { /* treated as render failure below */ }
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                if (v.BaseCts != cts) return; // superseded or cancelled
                v.BaseCts = null;
                v.PendingBase = null;
                v.ShownBase = key; // also on failure, so a broken page is not retried endlessly
                if (bmp != null) v.Base.Source = bmp;
            });
        });
    }

    /// <summary>Ensures a sharp detail tile for very large (zoomed) pages. Returns false if work was deferred.</summary>
    private bool UpdateDetail(int index, PageVisual v, bool renderNow)
    {
        int fullW = _pageW[index], fullH = _pageH[index];
        if ((double)fullW * fullH <= BaseBitmapPixelBudget)
        {
            if (v.ShownDetail != null || v.PendingDetail != null)
            {
                v.DetailCts?.Cancel(); v.DetailCts = null; v.PendingDetail = null;
                v.ShownDetail = null;
                v.Detail.Source = null;
                v.Detail.Visibility = Visibility.Collapsed;
            }
            return true;
        }

        // Visible part of the page, in page-local device pixels.
        double vx = _scroll.HorizontalOffset * _dpi, vy = _scroll.VerticalOffset * _dpi;
        double vw = ViewportWidthDip * _dpi, vh = ViewportHeightDip * _dpi;
        double x0 = Math.Max(0, vx - _pageLeft[index]), y0 = Math.Max(0, vy - _pageTop[index]);
        double x1 = Math.Min(fullW, vx + vw - _pageLeft[index]), y1 = Math.Min(fullH, vy + vh - _pageTop[index]);
        if (x1 <= x0 || y1 <= y0) return true;
        var visible = new Int32Rect((int)x0, (int)y0, (int)Math.Ceiling(x1) - (int)x0, (int)Math.Ceiling(y1) - (int)y0);

        bool Matches(DetailKey? k) => k is { } d && d.Generation == _generation && d.Rotation == _rotation
                                     && d.FullWidth == fullW && d.FullHeight == fullH && d.Covers(visible);
        if (Matches(v.ShownDetail) || Matches(v.PendingDetail)) return true;
        if (!renderNow) return false;

        // Render the visible part plus a margin so small scrolls stay sharp.
        double mx = vw / 4, my = vh / 4;
        int rx0 = (int)Math.Max(0, visible.X - mx), ry0 = (int)Math.Max(0, visible.Y - my);
        int rx1 = (int)Math.Min(fullW, visible.X + visible.Width + mx), ry1 = (int)Math.Min(fullH, visible.Y + visible.Height + my);
        var key = new DetailKey(_generation, _rotation, fullW, fullH, new Int32Rect(rx0, ry0, rx1 - rx0, ry1 - ry0));

        v.DetailCts?.Cancel();
        var cts = new CancellationTokenSource();
        v.DetailCts = cts;
        v.PendingDetail = key;
        var doc = _doc!;
        var token = cts.Token;
        PdfiumThread.Post(() =>
        {
            if (token.IsCancellationRequested) return;
            BitmapSource? bmp = null;
            try { bmp = doc.Render(index, key.FullWidth, key.FullHeight, key.Region, key.Rotation); }
            catch { /* ignored: the base bitmap stays visible */ }
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                if (v.DetailCts != cts) return;
                v.DetailCts = null;
                v.PendingDetail = null;
                if (bmp == null) return;
                // Geometry may have changed while rendering.
                if (!_visuals.TryGetValue(index, out var current) || current != v
                    || _pageW[index] != key.FullWidth || _pageH[index] != key.FullHeight || _rotation != key.Rotation)
                    return;
                v.ShownDetail = key;
                v.Detail.Source = bmp;
                Canvas.SetLeft(v.Detail, key.Region.X / _dpi);
                Canvas.SetTop(v.Detail, key.Region.Y / _dpi);
                v.Detail.Width = key.Region.Width / _dpi;
                v.Detail.Height = key.Region.Height / _dpi;
                v.Detail.Visibility = Visibility.Visible;
            });
        });
        return true;
    }

    private void UpdateCurrentPage(double vTop, double vBottom, int visFirst, int visLast)
    {
        // Keep the current page while it is completely visible (stable indicator, and a page
        // chosen via "go to page" near the end of the document stays selected).
        int cur = CurrentPage;
        if (cur >= visFirst && cur <= visLast && cur < _pageTop.Length
            && _pageTop[cur] >= vTop - 0.5 && _pageTop[cur] + _pageH[cur] <= vBottom + 0.5)
            return;

        // Scrolled to the very end: the last page is the current one.
        int last = _pageTop.Length - 1;
        if (visLast == last && vBottom >= _extentHpx - 1 && _pageTop[last] >= vTop - 0.5)
        {
            SetCurrentPage(last);
            return;
        }

        int best = visFirst;
        double bestVisible = -1;
        for (int i = visFirst; i <= visLast; i++)
        {
            double visible = Math.Min(vBottom, _pageTop[i] + _pageH[i]) - Math.Max(vTop, _pageTop[i]);
            if (visible > bestVisible + 0.5)
            {
                best = i;
                bestVisible = visible;
            }
        }
        SetCurrentPage(best);
    }

    private void SetCurrentPage(int index)
    {
        if (CurrentPage == index) return;
        CurrentPage = index;
        RaiseStateChanged();
    }

    private void RaiseStateChanged()
    {
        if (_doc != null && CurrentPage >= _doc.PageCount) CurrentPage = Math.Max(0, _doc.PageCount - 1);
        if (_doc == null) CurrentPage = 0;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    // ------------------------------------------------------------------ events

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_doc == null || _relayoutDepth > 0) return;
        if (e.ViewportWidthChange != 0 || e.ViewportHeightChange != 0)
        {
            // Window resized (or scrollbar appeared): keep the top-centre document point in place.
            var anchor = CaptureAnchor(new Point(_scroll.ViewportWidth / 2, 0));
            Relayout(anchor);
            UpdateVisuals(renderStale: false);
            ScheduleDeferred();
            return;
        }
        UpdateVisuals(renderStale: false);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        var anchor = CaptureAnchor(new Point(0, 0));
        _dpi = newDpi.DpiScaleX;
        Relayout(anchor);
        UpdateVisuals(renderStale: true);
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            e.Handled = true;
            if (_doc == null) return;
            ZoomBy(Math.Pow(1.1, e.Delta / 120.0), e.GetPosition(_scroll));
        }
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            _scroll.ScrollToHorizontalOffset(_scroll.HorizontalOffset - e.Delta);
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_doc == null || Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) return;
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        bool fitPage = _zoomMode == ZoomMode.FitPage;
        bool noHorizontal = _scroll.ScrollableWidth <= 0.5;
        switch (e.Key)
        {
            case Key.PageDown when fitPage:
            case Key.Space when fitPage && !shift:
            case Key.Right when noHorizontal:
                NextPage(); e.Handled = true; break;
            case Key.PageUp when fitPage:
            case Key.Space when fitPage && shift:
            case Key.Left when noHorizontal:
                PreviousPage(); e.Handled = true; break;
            case Key.Space:
                if (shift) _scroll.PageUp(); else _scroll.PageDown();
                e.Handled = true; break;
            case Key.Home:
                GoToStart(); e.Handled = true; break;
            case Key.End:
                GoToEnd(); e.Handled = true; break;
        }
    }

    private void OnPanStart(object sender, MouseButtonEventArgs e)
    {
        if (_doc == null) return;
        _scroll.Focus();
        _isPanning = _canvas.CaptureMouse();
        if (!_isPanning) return;
        _panStart = e.GetPosition(_scroll);
        _panStartH = _scroll.HorizontalOffset;
        _panStartV = _scroll.VerticalOffset;
        _canvas.Cursor = Cursors.ScrollAll;
        e.Handled = true;
    }

    private void OnPanMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning) return;
        var p = e.GetPosition(_scroll);
        _scroll.ScrollToHorizontalOffset(_panStartH - (p.X - _panStart.X));
        _scroll.ScrollToVerticalOffset(_panStartV - (p.Y - _panStart.Y));
    }

    private void OnPanEnd(object sender, MouseButtonEventArgs e)
    {
        if (_isPanning) _canvas.ReleaseMouseCapture();
        EndPan();
    }

    private void EndPan()
    {
        _isPanning = false;
        _canvas.Cursor = null;
    }
}
