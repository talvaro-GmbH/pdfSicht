using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using PdfSicht.Pdfium;
using PdfSicht.Printing;

namespace PdfSicht;

/// <summary>
/// Print dialog in the style of Acrobat Reader / Word: printer, copies, page range, page
/// scaling, pages per sheet, orientation, paper, duplex, and a preview of every printed side.
/// Owns <see cref="_doc"/> (a document instance of its own, used for the preview).
/// </summary>
public partial class PrintWindow : Window
{
    private const int LowResolutionDpi = 150;

    private readonly PdfiumDocument _doc;
    private readonly int _currentPage;
    private readonly string _documentName;
    private readonly StoredPrintSettings _stored;
    private readonly DispatcherTimer _previewTimer;
    private readonly Dictionary<(int Page, int W, int H, int Rot), BitmapSource> _thumbs = new();
    private readonly bool _initialized;

    private PrinterInfo? _printer;
    private DevMode? _devMode;
    private PaperGeometry? _portrait, _landscape;
    private string? _printerError;
    private PrintLayoutResult? _layout;
    private int _sheetIndex;

    private int _printerVersion;
    private int _geometryVersion;
    private int _previewVersion;
    private bool _suppress;
    private bool _isModal;
    /// <summary>The grayscale choice before a black-and-white printer forced it on.</summary>
    private bool? _grayBeforeForced;

    private CancellationTokenSource? _printCts;
    private bool _closeAfterPrint;

    /// <summary>Status message for the main window after the dialog closed (null: nothing printed).</summary>
    public string? ResultMessage { get; private set; }

    /// <summary>For tests: output file for print-to-file printers instead of asking.</summary>
    internal string? OutputFileOverride { get; set; }

    /// <summary>Completes when the selected printer has been queried and the layout is ready.</summary>
    internal Task PrinterReady => _printerReady.Task;
    private TaskCompletionSource _printerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal PrintWindow(PdfiumDocument doc, int currentPage, string documentName)
    {
        _doc = doc;
        _currentPage = Math.Clamp(currentPage, 0, Math.Max(0, doc.PageCount - 1));
        _documentName = documentName;
        _stored = PrintSettingsStore.Load();

        InitializeComponent();
        // Fit small screens (the options scroll then).
        Height = Math.Max(MinHeight, Math.Min(Height, SystemParameters.WorkArea.Height - 24));
        Width = Math.Max(MinWidth, Math.Min(Width, SystemParameters.WorkArea.Width - 24));

        _previewTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(60) };
        _previewTimer.Tick += (_, _) =>
        {
            _previewTimer.Stop();
            RenderPreview();
        };

        CurrentPageRadio.Content = $"Aktuelle Seite ({_currentPage + 1})";
        foreach (int n in PrintLayout.PagesPerSheetChoices) PerSheetBox.Items.Add(n.ToString(CultureInfo.CurrentCulture));

        // Remembered options
        ScalingBox.SelectedIndex = (int)_stored.Scaling;
        CustomScaleBox.Text = Math.Round(_stored.CustomScale * 100).ToString(CultureInfo.CurrentCulture);
        PerSheetBox.SelectedIndex = Array.IndexOf(PrintLayout.PagesPerSheetChoices, _stored.PagesPerSheet);
        OrientationBox.SelectedIndex = (int)_stored.Orientation;
        BorderBox.IsChecked = _stored.PageBorder;
        GrayscaleBox.IsChecked = _stored.Grayscale;
        CollateBox.IsChecked = _stored.Collate;
        AsImageBox.IsChecked = _stored.AsImage;
        DuplexBox.SelectedIndex = 0;

        if (doc.PrintPermission == PrintPermission.LowResolution)
        {
            AsImageBox.IsChecked = true;
            AsImageBox.IsEnabled = false;
            PermissionText.Text = $"Der Ersteller des Dokuments erlaubt nur den Druck in niedriger Auflösung ({LowResolutionDpi} dpi).";
            PermissionText.Visibility = Visibility.Visible;
        }

        Title = $"Drucken – {documentName}";
        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += async (_, _) =>
        {
            await LoadPrintersAsync();
            if (IsLoaded && !IsKeyboardFocusWithin) PrintButton.Focus(); // Enter prints, like in Word and Acrobat
        };
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            _previewTimer.Stop();
            _previewVersion++;
            _printerVersion++;
            PdfiumThread.Post(_doc.Dispose);
        };

        _initialized = true;
        UpdateControlStates();
    }

    /// <summary>Shows the dialog modally. Returns true if something was sent to the printer.</summary>
    internal bool ShowModal()
    {
        _isModal = true;
        return ShowDialog() == true;
    }

    // ------------------------------------------------------------------ printers

    private async Task LoadPrintersAsync()
    {
        PrinterStatusText.Text = "Drucker werden gesucht …";
        List<string> names;
        string? defaultName;
        try
        {
            (names, defaultName) = await Task.Run(() => (Printers.GetPrinterNames(), Printers.GetDefaultPrinterName()));
        }
        catch (Exception ex)
        {
            names = new List<string>();
            defaultName = null;
            PrinterStatusText.Text = "Drucker konnten nicht ermittelt werden: " + ex.Message;
        }
        if (!IsLoaded) return;

        if (names.Count == 0)
        {
            _printerError = "Es ist kein Drucker installiert.";
            PrinterStatusText.Text = _printerError;
            UseFallbackGeometry();
            _printerReady.TrySetResult();
            return;
        }

        string? select = names.FirstOrDefault(n => string.Equals(n, _stored.Printer, StringComparison.OrdinalIgnoreCase))
                         ?? names.FirstOrDefault(n => string.Equals(n, defaultName, StringComparison.OrdinalIgnoreCase))
                         ?? names[0];
        _suppress = true;
        foreach (var n in names)
        {
            var item = new ComboBoxItem { Content = n, Tag = n };
            if (string.Equals(n, defaultName, StringComparison.OrdinalIgnoreCase)) item.Content = n + " (Standard)";
            PrinterBox.Items.Add(item);
        }
        PrinterBox.SelectedIndex = names.IndexOf(select);
        _suppress = false;
        await SelectPrinterAsync(select);
    }

    /// <summary>Selects a printer by name (also used by tests). Completes when the layout is ready.</summary>
    internal async Task SelectPrinterAsync(string name)
    {
        int version = ++_printerVersion;
        if (_printerReady.Task.IsCompleted) _printerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _suppress = true;
        foreach (ComboBoxItem item in PrinterBox.Items)
            if (string.Equals((string)item.Tag, name, StringComparison.OrdinalIgnoreCase)) PrinterBox.SelectedItem = item;
        _suppress = false;

        PrinterStatusText.Text = "Drucker wird abgefragt …";
        _printer = null;
        _printerError = null;
        UpdateControlStates();

        PrinterInfo? info = null;
        try
        {
            info = await Task.Run(() => Printers.Query(name));
        }
        catch (Exception ex)
        {
            if (version != _printerVersion) return;
            _printerError = $"„{name}“ ist nicht verfügbar: {ex.Message}";
        }
        if (version != _printerVersion) return;

        _printer = info;
        _devMode = info?.DefaultDevMode.Clone();
        bool sameAsStored = string.Equals(name, _stored.Printer, StringComparison.OrdinalIgnoreCase);

        _suppress = true;
        PaperBox.Items.Clear();
        if (info != null && _devMode != null)
        {
            short paper = sameAsStored && _stored.Paper != 0 && info.Papers.Any(p => p.Id == _stored.Paper) ? _stored.Paper : _devMode.PaperSize;
            foreach (var p in info.Papers)
            {
                var item = new ComboBoxItem { Content = p.Name, Tag = p };
                if (!p.SizeMm.IsEmpty) item.ToolTip = FormatMm(p.SizeMm.Width, p.SizeMm.Height);
                PaperBox.Items.Add(item);
                if (p.Id == paper) PaperBox.SelectedItem = item;
            }
            if (PaperBox.SelectedItem == null)
            {
                PaperBox.Items.Insert(0, new ComboBoxItem { Content = "Wie im Druckertreiber eingestellt", Tag = null });
                PaperBox.SelectedIndex = 0;
            }

            DuplexMode duplex = sameAsStored && _stored.Duplex is { } d ? d : _devMode.Duplex;
            DuplexBox.SelectedIndex = info.SupportsDuplex ? (int)duplex : 0;
            if (!info.SupportsColor)
            {
                // Black-and-white printer: show the preview in grey, remember the user's choice.
                _grayBeforeForced ??= GrayscaleBox.IsChecked == true;
                GrayscaleBox.IsChecked = true;
            }
            else if (_grayBeforeForced is { } before)
            {
                GrayscaleBox.IsChecked = before;
                _grayBeforeForced = null;
            }
            PrinterStatusText.Text = DescribePrinter(info);
        }
        else
        {
            PrinterStatusText.Text = _printerError ?? "";
        }
        _suppress = false;

        if (info == null)
        {
            UseFallbackGeometry();
            _printerReady.TrySetResult();
            return;
        }
        await UpdateGeometryAsync();
        if (version == _printerVersion) _printerReady.TrySetResult();
    }

    private static string DescribePrinter(PrinterInfo info)
    {
        var parts = new List<string>();
        if (info.PrintsToFile) parts.Add("druckt in eine Datei");
        if (info.SupportsDuplex) parts.Add("beidseitig möglich");
        if (!info.SupportsColor) parts.Add("schwarzweiß");
        return parts.Count > 0 ? string.Join(" · ", parts) : "Bereit";
    }

    /// <summary>Re-queries paper size and printable area for both orientations.</summary>
    private async Task UpdateGeometryAsync()
    {
        if (_printer == null || _devMode == null) return;
        int version = ++_geometryVersion;
        var printer = _printer;
        var portraitMode = BuildDevMode(landscape: false, forPrinting: false);
        var landscapeMode = BuildDevMode(landscape: true, forPrinting: false);
        try
        {
            var (p, l) = await Task.Run(() =>
            {
                var p = Printers.GetGeometry(printer.Name, Printers.Merge(printer.Name, portraitMode));
                var l = Printers.GetGeometry(printer.Name, Printers.Merge(printer.Name, landscapeMode));
                // Drivers without an orientation setting always print on portrait paper: lay out
                // on that paper (the job reads the same geometry from the printer), auto-rotation
                // then still turns landscape pages.
                if (!l.IsLandscape && !p.IsLandscape) l = p;
                return (p, l);
            });
            if (!IsLoaded || version != _geometryVersion || printer != _printer) return;
            _portrait = p;
            _landscape = l;
            _printerError = null; // only geometry errors can be pending here (an earlier paper size failed)
        }
        catch (Exception ex)
        {
            if (!IsLoaded || version != _geometryVersion || printer != _printer) return;
            _printerError = "Papierformat konnte nicht abgefragt werden: " + ex.Message;
            UseFallbackGeometry();
            return;
        }
        Rebuild();
    }

    private void UseFallbackGeometry()
    {
        // A4 without margins, so the preview still shows something.
        _portrait = PaperGeometry.FromPoints(595.28, 841.89);
        _landscape = PaperGeometry.FromPoints(841.89, 595.28);
        Rebuild();
    }

    /// <summary>The driver settings for the current choices.</summary>
    private DevMode BuildDevMode(bool landscape, bool forPrinting)
    {
        var dm = _devMode!.Clone();
        var info = _printer!;
        dm.Landscape = landscape;
        if (PaperBox.SelectedItem is ComboBoxItem { Tag: PaperOption paper }) dm.PaperSize = paper.Id;
        if (info.SupportsDuplex) dm.Duplex = SelectedDuplex;
        if (info.SupportsColor) dm.Color = GrayscaleBox.IsChecked != true;
        if (forPrinting)
        {
            var (driverCopies, _) = CopyStrategy(info);
            dm.Copies = (short)driverCopies;
            dm.Collate = CollateBox.IsChecked == true;
        }
        return dm;
    }

    /// <summary>Copies made by the driver vs. by PdfSicht (when the driver cannot do it as requested).</summary>
    private (int Driver, int Manual) CopyStrategy(PrinterInfo info)
    {
        int copies = ParseCopies() ?? 1;
        if (copies <= 1) return (1, 1);
        bool collate = CollateBox.IsChecked == true;
        bool driverCan = info.MaxCopies >= copies && (!collate || info.SupportsCollate);
        return driverCan ? (copies, 1) : (1, copies);
    }

    // ------------------------------------------------------------------ options -> layout

    private DuplexMode SelectedDuplex => DuplexBox.SelectedIndex switch { 1 => DuplexMode.LongEdge, 2 => DuplexMode.ShortEdge, _ => DuplexMode.None };
    private PageScaling SelectedScaling => ScalingBox.SelectedIndex is >= 0 and <= 3 ? (PageScaling)ScalingBox.SelectedIndex : PageScaling.ShrinkOversized;
    private OrientationMode SelectedOrientation => OrientationBox.SelectedIndex is >= 0 and <= 2 ? (OrientationMode)OrientationBox.SelectedIndex : OrientationMode.Auto;
    private int SelectedPerSheet => PerSheetBox.SelectedIndex >= 0 ? PrintLayout.PagesPerSheetChoices[PerSheetBox.SelectedIndex] : 1;

    private int? ParseCopies() =>
        int.TryParse(CopiesBox.Text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out int n) && n >= 1 && n <= 999 ? n : null;

    private double? ParseCustomScale()
    {
        string t = CustomScaleBox.Text.Replace("%", "").Trim();
        if (double.TryParse(t, NumberStyles.Float, CultureInfo.CurrentCulture, out double v) ||
            double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
            if (v >= 1 && v <= 1000) return v / 100;
        return null;
    }

    /// <summary>Pages to print (0-based, in order) or an error message.</summary>
    private List<int>? SelectedPages(out string? error)
    {
        error = null;
        List<int>? pages;
        if (CurrentPageRadio.IsChecked == true) pages = new List<int> { _currentPage };
        else if (RangeRadio.IsChecked == true)
        {
            pages = PrintLayout.ParsePageRange(RangeBox.Text, _doc.PageCount, out error);
            if (pages == null) return null;
        }
        else pages = Enumerable.Range(0, _doc.PageCount).ToList();

        var subset = SubsetBox.SelectedIndex switch { 1 => PageSubset.Odd, 2 => PageSubset.Even, _ => PageSubset.All };
        pages = PrintLayout.ApplySubset(pages, subset, ReverseBox.IsChecked == true);
        if (pages.Count == 0) error = "Im gewählten Bereich gibt es keine passenden Seiten.";
        return pages.Count == 0 ? null : pages;
    }

    private PrintLayoutOptions CurrentOptions() => new()
    {
        Scaling = SelectedScaling,
        CustomScale = ParseCustomScale() ?? 1.0,
        Orientation = SelectedOrientation,
        PagesPerSheet = SelectedPerSheet,
    };

    /// <summary>Recomputes the layout from the current options and refreshes the preview.</summary>
    private void Rebuild()
    {
        if (!_initialized) return;
        UpdateControlStates();
        string? error = null;
        _layout = null;
        if (_portrait is { } portrait && _landscape is { } landscape)
        {
            var pages = SelectedPages(out error);
            if (pages != null)
                _layout = PrintLayout.Build(_doc.GetPageSize, pages, CurrentOptions(), portrait, landscape);
        }
        if (error == null && ParseCopies() == null) error = "Bitte als Anzahl der Kopien eine Zahl von 1 bis 999 eingeben.";
        if (error == null && SelectedScaling == PageScaling.Custom && SelectedPerSheet == 1 && ParseCustomScale() == null)
            error = "Bitte einen Maßstab von 1 bis 1000 % eingeben.";
        error ??= _printerError;

        ErrorText.Text = error ?? "";
        PrintButton.IsEnabled = error == null && _layout is { Sheets.Count: > 0 } && _printer != null && _printCts == null;

        if (_layout != null) _sheetIndex = Math.Clamp(_sheetIndex, 0, Math.Max(0, _layout.Sheets.Count - 1));
        UpdateSheetNavigation();
        SchedulePreview();
    }

    private void UpdateControlStates()
    {
        bool nUp = SelectedPerSheet > 1;
        ScalingBox.IsEnabled = !nUp;
        CustomScalePanel.Visibility = !nUp && SelectedScaling == PageScaling.Custom ? Visibility.Visible : Visibility.Collapsed;
        BorderBox.IsEnabled = true;
        bool havePrinter = _printer != null;
        PropertiesButton.IsEnabled = havePrinter && _printCts == null;
        PaperBox.IsEnabled = havePrinter && PaperBox.Items.Count > 0;
        DuplexBox.IsEnabled = havePrinter && _printer!.SupportsDuplex;
        GrayscaleBox.IsEnabled = !havePrinter || _printer!.SupportsColor;
        CollateBox.IsEnabled = (ParseCopies() ?? 1) > 1;
        RangeHint.Text = $"z. B. 1-3, 5, 8-   (Dokument: {_doc.PageCount} {(_doc.PageCount == 1 ? "Seite" : "Seiten")})";
    }

    private void UpdateSheetNavigation()
    {
        int count = _layout?.Sheets.Count ?? 0;
        SheetText.Text = count > 0 ? $"{_sheetIndex + 1} / {count}" : "–";
        PrevSheetButton.IsEnabled = count > 0 && _sheetIndex > 0;
        NextSheetButton.IsEnabled = count > 0 && _sheetIndex < count - 1;

        if (_layout == null || count == 0)
        {
            SummaryText.Text = "";
            return;
        }
        var paper = _layout.Paper;
        string paperName = PaperBox.SelectedItem is ComboBoxItem { Tag: PaperOption p } ? p.Name + ", " : "";
        string size = FormatMm(paper.Width / 72 * 25.4, paper.Height / 72 * 25.4);
        int copies = ParseCopies() ?? 1;
        bool duplex = SelectedDuplex != DuplexMode.None && _printer?.SupportsDuplex == true;
        int perCopy = duplex ? (count + 1) / 2 : count;
        int total = perCopy * copies;
        string sheets = total == 1 ? "1 Blatt" : $"{total} Blatt";
        string landscape = _layout.Landscape ? "quer" : "hoch";
        SummaryText.Text = $"{paperName}{size} {landscape} · {sheets} Papier" + (duplex ? " (beidseitig)" : "");
    }

    private static string FormatMm(double w, double h) =>
        string.Format(CultureInfo.CurrentCulture, "{0:0.#} × {1:0.#} cm", w / 10, h / 10);

    // ------------------------------------------------------------------ preview

    private void SchedulePreview()
    {
        _previewTimer.Stop();
        _previewTimer.Start();
    }

    private void RenderPreview()
    {
        int version = ++_previewVersion;
        PaperCanvas.Children.Clear();

        if (_layout == null || _layout.Sheets.Count == 0)
        {
            PaperShadow.Visibility = Visibility.Collapsed;
            PreviewMessage.Text = _portrait == null ? "Vorschau wird vorbereitet …" : "Keine Seiten zum Drucken";
            PreviewMessage.Visibility = Visibility.Visible;
            return;
        }

        var paper = _layout.Paper;
        double availW = PreviewHost.ActualWidth, availH = PreviewHost.ActualHeight;
        if (availW < 20 || availH < 20) return;
        double k = Math.Min(availW / paper.Width, availH / paper.Height); // DIP per point
        PaperShadow.Width = Math.Round(paper.Width * k);
        PaperShadow.Height = Math.Round(paper.Height * k);
        PaperShadow.Visibility = Visibility.Visible;
        PreviewMessage.Visibility = Visibility.Collapsed;

        var printable = paper.Printable;
        if (printable.Width < paper.Width - 0.5 || printable.Height < paper.Height - 0.5)
        {
            var area = new Rectangle
            {
                Width = printable.Width * k,
                Height = printable.Height * k,
                Stroke = new SolidColorBrush(Color.FromRgb(0xC8, 0xCB, 0xCF)),
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 4, 3 },
                ToolTip = "Bedruckbarer Bereich",
            };
            Canvas.SetLeft(area, printable.X * k);
            Canvas.SetTop(area, printable.Y * k);
            PaperCanvas.Children.Add(area);
        }

        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        bool gray = GrayscaleBox.IsChecked == true;
        bool border = BorderBox.IsChecked == true;
        var sheet = _layout.Sheets[_sheetIndex];
        var doc = _doc;
        foreach (var p in sheet.Pages)
        {
            var r = new Rect(p.Target.X * k, p.Target.Y * k, p.Target.Width * k, p.Target.Height * k);
            var image = new Image { Width = r.Width, Height = r.Height, Stretch = Stretch.Fill };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            var white = new Border { Width = r.Width, Height = r.Height, Background = Brushes.White, Child = image };
            if (border) { white.BorderBrush = Brushes.Black; white.BorderThickness = new Thickness(1); }
            else if (sheet.Pages.Count > 1) { white.BorderBrush = new SolidColorBrush(Color.FromRgb(0xE0, 0xE0, 0xE0)); white.BorderThickness = new Thickness(0.5); }
            Canvas.SetLeft(white, r.X);
            Canvas.SetTop(white, r.Y);
            PaperCanvas.Children.Add(white);

            int pw = Math.Max(1, (int)Math.Round(r.Width * scale)), ph = Math.Max(1, (int)Math.Round(r.Height * scale));
            // Pages bigger than the paper preview are only needed in the visible size.
            if ((long)pw * ph > 6_000_000) { double f = Math.Sqrt(6_000_000.0 / ((long)pw * ph)); pw = (int)(pw * f); ph = (int)(ph * f); }
            var key = (p.PageIndex, pw, ph, p.Rotation);
            if (_thumbs.TryGetValue(key, out var cached))
            {
                image.Source = gray ? ToGray(cached) : cached;
                continue;
            }
            int index = p.PageIndex, rotation = p.Rotation;
            PdfiumThread.Post(() =>
            {
                if (version != _previewVersion) return; // superseded (read without lock: only an optimisation)
                BitmapSource? bmp = null;
                try { bmp = doc.Render(index, pw, ph, new Int32Rect(0, 0, pw, ph), rotation); }
                catch { /* page left blank */ }
                Dispatcher.BeginInvoke(() =>
                {
                    if (bmp == null) return;
                    if (_thumbs.Count > 64) _thumbs.Clear();
                    _thumbs[key] = bmp;
                    if (version == _previewVersion) image.Source = gray ? ToGray(bmp) : bmp;
                });
            });
        }
    }

    private static BitmapSource ToGray(BitmapSource source)
    {
        var gray = new FormatConvertedBitmap(source, PixelFormats.Gray8, null, 0);
        gray.Freeze();
        return gray;
    }

    // ------------------------------------------------------------------ printing

    private async void PrintButton_Click(object sender, RoutedEventArgs e) => await PrintAsync();

    /// <summary>Prints with the current settings. Returns true on success.</summary>
    internal async Task<bool> PrintAsync()
    {
        Rebuild();
        if (!PrintButton.IsEnabled || _layout == null || _printer == null || _devMode == null) return false;
        var printer = _printer;
        var layout = _layout;

        string? outputFile = OutputFileOverride;
        if (outputFile == null && printer.PrintsToFile && printer.OutputFileType is { } type)
        {
            var dlg = new SaveFileDialog
            {
                Title = $"Druckausgabe speichern ({printer.Name})",
                Filter = type.Filter,
                DefaultExt = type.Extension,
                FileName = System.IO.Path.GetFileNameWithoutExtension(_documentName) + type.Extension,
                OverwritePrompt = true,
            };
            if (dlg.ShowDialog(this) != true) return false;
            outputFile = dlg.FileName;
            if (string.Equals(System.IO.Path.GetExtension(outputFile), ".pdf", StringComparison.OrdinalIgnoreCase)
                && IsSameFile(outputFile, _documentName)) return false;
        }

        var (_, manualCopies) = CopyStrategy(printer);
        DevMode devMode;
        try
        {
            devMode = Printers.Merge(printer.Name, BuildDevMode(layout.Landscape, forPrinting: true));
        }
        catch (Exception ex)
        {
            ShowError("Die Druckereinstellungen konnten nicht übernommen werden: " + ex.Message);
            return false;
        }

        var request = new PrintRequest
        {
            PrinterName = printer.Name,
            DevMode = devMode,
            Layout = layout,
            DocumentName = _documentName,
            ManualCopies = manualCopies,
            Collate = CollateBox.IsChecked == true,
            Duplex = printer.SupportsDuplex ? SelectedDuplex : DuplexMode.None,
            Grayscale = GrayscaleBox.IsChecked == true,
            AsImage = AsImageBox.IsChecked == true,
            ImageDpi = _doc.PrintPermission == PrintPermission.LowResolution ? LowResolutionDpi : 300,
            PageBorder = BorderBox.IsChecked == true,
            OutputFile = outputFile,
        };
        SaveSettings();

        var cts = new CancellationTokenSource();
        _printCts = cts;
        SetPrinting(true);
        PdfiumDocument? jobDoc = null;
        PrintResult? result = null;
        string? error = null;
        try
        {
            jobDoc = await PdfiumThread.InvokeAsync(() => PdfiumDocument.Load(_doc.Data, _doc.Password));
            var progress = new Progress<(int Done, int Total)>(p =>
            {
                if (_printCts != cts) return; // late report after the job ended
                Progress.Maximum = Math.Max(1, p.Total);
                Progress.Value = p.Done;
                ProgressText.Text = p.Done < p.Total ? $"Seite {p.Done + 1} von {p.Total} wird gesendet …" : "Wird abgeschlossen …";
            });
            result = await PrintJob.RunAsync(jobDoc, request, progress, cts.Token);
        }
        catch (OperationCanceledException)
        {
            ResultMessage = "Drucken abgebrochen";
        }
        catch (Exception ex)
        {
            error = "Drucken fehlgeschlagen: " + ex.Message;
        }
        finally
        {
            if (jobDoc != null) PdfiumThread.Post(jobDoc.Dispose);
            _printCts = null;
            cts.Dispose();
        }

        if (result != null)
        {
            int sides = layout.Sheets.Count;
            string what = sides == 1 ? "1 Seite" : $"{sides} Seiten";
            if ((ParseCopies() ?? 1) is > 1 and var copies) what += $" × {copies} Kopien";
            ResultMessage = result.FailedPages > 0
                ? $"{what} an „{printer.Name}“ gesendet – {result.FailedPages} nicht druckbar"
                : $"{what} an „{printer.Name}“ gesendet";
            if (result.FailedPages > 0 && IsLoaded)
                MessageBox.Show(this, $"{result.FailedPages} Seite(n) konnten nicht gedruckt werden. Tipp: Unter „Erweitert“ die Option „Als Bild drucken“ versuchen.",
                    "Drucken", MessageBoxButton.OK, MessageBoxImage.Warning);
            Finish(true);
            return true;
        }
        if (error != null) ShowError(error);
        if (_closeAfterPrint) Finish(false);
        else if (IsLoaded) SetPrinting(false);
        return false;
    }

    private bool IsSameFile(string outputFile, string documentName)
    {
        // Printing to PDF over the open file itself would destroy it while it is displayed.
        if (Owner is MainWindow mw && mw.FilePath is { } open &&
            string.Equals(System.IO.Path.GetFullPath(outputFile), open, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, $"„{documentName}“ ist gerade geöffnet und kann nicht überschrieben werden. Bitte einen anderen Dateinamen wählen.",
                "Drucken", MessageBoxButton.OK, MessageBoxImage.Warning);
            return true;
        }
        return false;
    }

    private void SetPrinting(bool printing)
    {
        OptionsPanel.IsEnabled = !printing;
        PrevSheetButton.IsEnabled = NextSheetButton.IsEnabled = !printing;
        ProgressPanel.Visibility = printing ? Visibility.Visible : Visibility.Collapsed;
        if (printing)
        {
            ErrorText.Text = "";
            Progress.Value = 0;
            ProgressText.Text = "Druckauftrag wird vorbereitet …";
        }
        PrintButton.IsEnabled = !printing;
        if (!printing) Rebuild();
    }

    private void ShowError(string message)
    {
        if (!IsLoaded) return;
        MessageBox.Show(this, message, "Drucken", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void Finish(bool result)
    {
        if (!IsLoaded) return;
        if (_isModal) DialogResult = result;
        else Close();
    }

    private void SaveSettings()
    {
        if (_printer == null) return;
        PrintSettingsStore.Save(new StoredPrintSettings
        {
            Printer = _printer.Name,
            Paper = PaperBox.SelectedItem is ComboBoxItem { Tag: PaperOption p } ? p.Id : (short)0,
            Duplex = _printer.SupportsDuplex ? SelectedDuplex : _stored.Duplex,
            Grayscale = _grayBeforeForced ?? GrayscaleBox.IsChecked == true,
            Collate = CollateBox.IsChecked == true,
            Scaling = SelectedScaling,
            CustomScale = ParseCustomScale() ?? _stored.CustomScale,
            Orientation = SelectedOrientation,
            PagesPerSheet = SelectedPerSheet,
            PageBorder = BorderBox.IsChecked == true,
            AsImage = AsImageBox.IsEnabled ? AsImageBox.IsChecked == true : _stored.AsImage,
        });
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_printCts == null) return;
        // Let the running job end cleanly (AbortDoc) before the window goes away.
        e.Cancel = true;
        _closeAfterPrint = true;
        _printCts.Cancel();
        ProgressText.Text = "Wird abgebrochen …";
    }

    // ------------------------------------------------------------------ event handlers

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _suppress) return;
        Rebuild();
    }

    private async void PrinterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _suppress || PrinterBox.SelectedItem is not ComboBoxItem { Tag: string name }) return;
        await SelectPrinterAsync(name);
    }

    private async void PaperBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _suppress) return;
        UpdateSheetNavigation();
        await UpdateGeometryAsync();
    }

    private async void PropertiesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_printer == null || _devMode == null) return;
        var printer = _printer;
        bool landscape = _layout?.Landscape ?? false;
        DevMode? result;
        try
        {
            var current = Printers.Merge(printer.Name, BuildDevMode(landscape, forPrinting: true));
            result = Printers.ShowProperties(new WindowInteropHelper(this).Handle, printer.Name, current);
        }
        catch (Exception ex)
        {
            ShowError("Die Druckereigenschaften konnten nicht geöffnet werden: " + ex.Message);
            return;
        }
        if (result == null || printer != _printer) return;

        _devMode = result;
        _suppress = true;
        // Take over what was changed in the driver's dialog.
        if (result.HasOrientation && result.Landscape != landscape)
            OrientationBox.SelectedIndex = (int)(result.Landscape ? OrientationMode.Landscape : OrientationMode.Portrait);
        foreach (ComboBoxItem item in PaperBox.Items)
            if (item.Tag is PaperOption p && p.Id == result.PaperSize) PaperBox.SelectedItem = item;
        if (printer.SupportsDuplex) DuplexBox.SelectedIndex = (int)result.Duplex;
        if (printer.SupportsColor && result.Color is { } color) GrayscaleBox.IsChecked = !color;
        if (result.Copies > 1) CopiesBox.Text = result.Copies.ToString(CultureInfo.CurrentCulture);
        _suppress = false;
        await UpdateGeometryAsync();
    }

    private void CopiesUp_Click(object sender, RoutedEventArgs e) => StepCopies(+1);
    private void CopiesDown_Click(object sender, RoutedEventArgs e) => StepCopies(-1);

    private void StepCopies(int delta)
    {
        int n = Math.Clamp((ParseCopies() ?? 1) + delta, 1, 999);
        CopiesBox.Text = n.ToString(CultureInfo.CurrentCulture);
    }

    private void CopiesBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Up) { StepCopies(+1); e.Handled = true; }
        else if (e.Key == Key.Down) { StepCopies(-1); e.Handled = true; }
    }

    private void RangeBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_initialized || _suppress) return;
        if (RangeRadio.IsChecked != true) RangeRadio.IsChecked = true; // raises Checked -> Rebuild
        else Rebuild();
    }

    private void RangeBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (RangeBox.Text.Length > 0) RangeRadio.IsChecked = true;
    }

    private void PrevSheetButton_Click(object sender, RoutedEventArgs e) => StepSheet(-1);
    private void NextSheetButton_Click(object sender, RoutedEventArgs e) => StepSheet(+1);

    private void StepSheet(int delta)
    {
        if (_layout == null || _printCts != null) return;
        int next = Math.Clamp(_sheetIndex + delta, 0, Math.Max(0, _layout.Sheets.Count - 1));
        if (next == _sheetIndex) return;
        _sheetIndex = next;
        UpdateSheetNavigation();
        RenderPreview();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !(Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true }))
        {
            CancelButton_Click(this, e);
            e.Handled = true;
            return;
        }
        if (Keyboard.FocusedElement is TextBox || Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true }) return;
        switch (e.Key)
        {
            case Key.PageDown: StepSheet(+1); e.Handled = true; break;
            case Key.PageUp: StepSheet(-1); e.Handled = true; break;
        }
    }

    private void PreviewHost_SizeChanged(object sender, SizeChangedEventArgs e) => SchedulePreview();

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_printCts != null)
        {
            _printCts.Cancel();
            ProgressText.Text = "Wird abgebrochen …";
            return;
        }
        if (_isModal) DialogResult = false;
        else Close();
    }

    // ------------------------------------------------------------------ test hooks

    internal int SheetCount => _layout?.Sheets.Count ?? 0;
    internal PrintLayoutResult? Layout => _layout;
    internal string ErrorMessage => ErrorText.Text;
    internal bool CanPrint => PrintButton.IsEnabled;
}
