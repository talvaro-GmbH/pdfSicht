using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PdfSicht.Pdfium;

internal sealed class PdfPasswordRequiredException(bool passwordWasGiven)
    : Exception(passwordWasGiven ? "Das Kennwort ist falsch." : "Das Dokument ist kennwortgeschützt.")
{
    public bool PasswordWasGiven { get; } = passwordWasGiven;
}

internal sealed class PdfLoadException(string message) : Exception(message);

/// <summary>
/// A PDF document loaded from memory. The source file is not kept open, so it can be
/// overwritten by other programs while it is displayed.
/// All members except <see cref="PageCount"/>, <see cref="GetPageSize"/>, <see cref="Data"/>
/// and <see cref="Password"/> must be called on <see cref="PdfiumThread"/>.
/// </summary>
internal sealed class PdfiumDocument : IDisposable
{
    private const int PageCacheSize = 6;
    private const long MaxBitmapBytes = 256L * 1024 * 1024;

    private readonly byte[] _data;
    private GCHandle _pin;
    private IntPtr _doc;
    private IntPtr _form;
    private IntPtr _formInfo;
    private readonly Size[] _pageSizes; // in PDF points (1/72"), already including the page's /Rotate
    private readonly LinkedList<(int Index, IntPtr Page)> _pageCache = new();

    private PdfiumDocument(byte[] data, GCHandle pin, IntPtr doc, string? password)
    {
        _data = data;
        _pin = pin;
        _doc = doc;
        Password = password;

        int count = PdfiumNative.FPDF_GetPageCount(doc);
        if (count < 0) count = 0;
        _pageSizes = new Size[count];
        for (int i = 0; i < count; i++)
        {
            if (PdfiumNative.FPDF_GetPageSizeByIndex(doc, i, out double w, out double h) == 0 || !(w > 0) || !(h > 0)
                || double.IsInfinity(w) || double.IsInfinity(h))
            {
                w = 612; h = 792; // fall back to US Letter for broken page boxes
            }
            _pageSizes[i] = new Size(w, h);
        }

        // Form environment: makes PDFium draw interactive form fields (incl. their values).
        // A zero-filled FPDF_FORMFILLINFO (version 1) without any callbacks is valid; PDFium
        // checks every callback pointer before invoking it.
        _formInfo = Marshal.AllocHGlobal(1024);
        unsafe { new Span<byte>((void*)_formInfo, 1024).Clear(); }
        Marshal.WriteInt32(_formInfo, 1);
        _form = PdfiumNative.FPDFDOC_InitFormFillEnvironment(doc, _formInfo); // last statement: nothing can throw after it
    }

    public byte[] Data => _data;
    public string? Password { get; }
    public int PageCount => _pageSizes.Length;
    public bool IsDisposed => _doc == IntPtr.Zero;

    /// <summary>Page size in PDF points. Thread-safe (immutable after load).</summary>
    public Size GetPageSize(int index) => _pageSizes[index];

    /// <summary>Loads a document. Must run on <see cref="PdfiumThread"/>.</summary>
    public static PdfiumDocument Load(byte[] data, string? password)
    {
        EnsurePdfiumThread();
        if (PdfiumThread.InitError is { } initError) throw initError;
        if (data.Length == 0) throw new PdfLoadException("Die Datei ist leer.");

        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            IntPtr doc;
            unsafe
            {
                doc = PdfiumNative.FPDF_LoadMemDocument64((void*)pin.AddrOfPinnedObject(), (nuint)data.Length,
                    string.IsNullOrEmpty(password) ? null : password);
            }
            if (doc == IntPtr.Zero)
            {
                uint err = PdfiumNative.FPDF_GetLastError();
                throw err switch
                {
                    PdfiumNative.FPDF_ERR_PASSWORD => new PdfPasswordRequiredException(!string.IsNullOrEmpty(password)),
                    PdfiumNative.FPDF_ERR_FORMAT => new PdfLoadException("Die Datei ist keine gültige PDF-Datei oder beschädigt."),
                    PdfiumNative.FPDF_ERR_SECURITY => new PdfLoadException("Das Sicherheitsverfahren dieser PDF-Datei wird nicht unterstützt."),
                    PdfiumNative.FPDF_ERR_FILE => new PdfLoadException("Die Datei konnte nicht gelesen werden."),
                    _ => new PdfLoadException($"Die PDF-Datei konnte nicht geöffnet werden (Fehlercode {err})."),
                };
            }
            try
            {
                return new PdfiumDocument(data, pin, doc, password);
            }
            catch
            {
                // Constructor failed after the native document was opened: close it before
                // the pinned buffer is released.
                PdfiumNative.FPDF_CloseDocument(doc);
                throw;
            }
        }
        catch
        {
            pin.Free();
            throw;
        }
    }

    /// <summary>
    /// Renders (a region of) a page. The page is scaled to <paramref name="fullWidth"/> x
    /// <paramref name="fullHeight"/> device pixels (dimensions after rotation) and the
    /// <paramref name="region"/> of that image is returned as a frozen bitmap.
    /// </summary>
    /// <param name="rotation">Additional clockwise rotation in quarter turns (0..3).</param>
    public BitmapSource? Render(int pageIndex, int fullWidth, int fullHeight, Int32Rect region, int rotation)
    {
        EnsurePdfiumThread();
        if (IsDisposed || pageIndex < 0 || pageIndex >= PageCount) return null;
        if (fullWidth <= 0 || fullHeight <= 0 || region.Width <= 0 || region.Height <= 0) return null;

        IntPtr page = GetPage(pageIndex);
        if (page == IntPtr.Zero) return null;

        long stride = (long)region.Width * 4;
        long bufferSize = stride * region.Height;
        if (bufferSize > MaxBitmapBytes) return null;

        IntPtr buffer = IntPtr.Zero;
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            buffer = Marshal.AllocHGlobal((nint)bufferSize);
            bitmap = PdfiumNative.FPDFBitmap_CreateEx(region.Width, region.Height, PdfiumNative.FPDFBitmap_BGRx, buffer, (int)stride);
            if (bitmap == IntPtr.Zero) return null;

            PdfiumNative.FPDFBitmap_FillRect(bitmap, 0, 0, region.Width, region.Height, 0xFFFFFFFF);
            int flags = PdfiumNative.FPDF_ANNOT;
            PdfiumNative.FPDF_RenderPageBitmap(bitmap, page, -region.X, -region.Y, fullWidth, fullHeight, rotation & 3, flags);
            if (_form != IntPtr.Zero)
                PdfiumNative.FPDF_FFLDraw(_form, bitmap, page, -region.X, -region.Y, fullWidth, fullHeight, rotation & 3, flags);

            var source = BitmapSource.Create(region.Width, region.Height, 96, 96, PixelFormats.Bgr32, null,
                buffer, (int)bufferSize, (int)stride);
            source.Freeze();
            return source;
        }
        finally
        {
            if (bitmap != IntPtr.Zero) PdfiumNative.FPDFBitmap_Destroy(bitmap);
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        }
    }

    private IntPtr GetPage(int index)
    {
        for (var node = _pageCache.First; node != null; node = node.Next)
        {
            if (node.Value.Index == index)
            {
                _pageCache.Remove(node);
                _pageCache.AddFirst(node);
                return node.Value.Page;
            }
        }

        IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, index);
        if (page == IntPtr.Zero) return IntPtr.Zero;
        if (_form != IntPtr.Zero) PdfiumNative.FORM_OnAfterLoadPage(page, _form);
        _pageCache.AddFirst((index, page));

        while (_pageCache.Count > PageCacheSize)
        {
            var last = _pageCache.Last!;
            _pageCache.RemoveLast();
            ClosePage(last.Value.Page);
        }
        return page;
    }

    private void ClosePage(IntPtr page)
    {
        if (_form != IntPtr.Zero) PdfiumNative.FORM_OnBeforeClosePage(page, _form);
        PdfiumNative.FPDF_ClosePage(page);
    }

    public void Dispose()
    {
        EnsurePdfiumThread();
        if (_doc == IntPtr.Zero) return;

        foreach (var (_, page) in _pageCache) ClosePage(page);
        _pageCache.Clear();

        if (_form != IntPtr.Zero)
        {
            PdfiumNative.FPDFDOC_ExitFormFillEnvironment(_form);
            _form = IntPtr.Zero;
        }
        if (_formInfo != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_formInfo);
            _formInfo = IntPtr.Zero;
        }
        PdfiumNative.FPDF_CloseDocument(_doc);
        _doc = IntPtr.Zero;
        if (_pin.IsAllocated) _pin.Free();
    }

    private static void EnsurePdfiumThread()
    {
        if (!PdfiumThread.IsCurrent)
            throw new InvalidOperationException("PDFium must only be used on the PDFium thread.");
    }
}
