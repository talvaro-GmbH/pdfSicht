using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using PdfSicht.Pdfium;

namespace PdfSicht.Printing;

/// <summary>Everything needed to send one document to a printer.</summary>
internal sealed record PrintRequest
{
    public required string PrinterName { get; init; }
    /// <summary>Final driver settings (orientation, paper, duplex, colour, driver-side copies).</summary>
    public required DevMode DevMode { get; init; }
    public required PrintLayoutResult Layout { get; init; }
    public required string DocumentName { get; init; }
    /// <summary>Copies PdfSicht produces itself (1 if the driver makes the copies).</summary>
    public int ManualCopies { get; init; } = 1;
    public bool Collate { get; init; } = true;
    public DuplexMode Duplex { get; init; }
    public bool Grayscale { get; init; }
    public bool AsImage { get; init; }
    /// <summary>Resolution for <see cref="AsImage"/> (capped by the printer's resolution).</summary>
    public int ImageDpi { get; init; } = 300;
    public bool PageBorder { get; init; }
    /// <summary>Output file for print-to-file printers (otherwise the driver may ask for one).</summary>
    public string? OutputFile { get; init; }
}

internal sealed record PrintResult(int SheetsPrinted, int FailedPages);

internal static class PrintJob
{
    private const int ERROR_CANCELLED = 1223;
    private const double MaxImagePixels = 60_000_000;

    /// <summary>
    /// The sides to print, in order; null is an empty side (keeps copies on separate sheets
    /// when printing double-sided).
    /// </summary>
    public static List<PrintSheet?> Sequence(IReadOnlyList<PrintSheet> sheets, int copies, bool collate, bool duplex)
    {
        var sides = new List<PrintSheet?>();
        copies = Math.Max(1, copies);
        if (collate || copies == 1)
        {
            for (int c = 0; c < copies; c++)
            {
                sides.AddRange(sheets);
                if (duplex && sheets.Count % 2 == 1 && c < copies - 1) sides.Add(null);
            }
        }
        else if (duplex)
        {
            for (int i = 0; i < sheets.Count; i += 2)
            {
                bool last = i + 2 >= sheets.Count;
                for (int c = 0; c < copies; c++)
                {
                    sides.Add(sheets[i]);
                    if (i + 1 < sheets.Count) sides.Add(sheets[i + 1]);
                    else if (!(last && c == copies - 1)) sides.Add(null);
                }
            }
        }
        else
        {
            foreach (var sheet in sheets)
                for (int c = 0; c < copies; c++) sides.Add(sheet);
        }
        return sides;
    }

    /// <summary>
    /// Prints. <paramref name="doc"/> must be a document instance used only for this job (it is
    /// modified by flattening). Must be called on the UI thread: the job is started there (some
    /// drivers show UI when a job starts), pages are rendered on the PDFium thread.
    /// </summary>
    /// <exception cref="OperationCanceledException">Cancelled by the user (also in the driver's file dialog).</exception>
    public static async Task<PrintResult> RunAsync(PdfiumDocument doc, PrintRequest request,
        IProgress<(int Done, int Total)>? progress, CancellationToken cancel)
    {
        var sides = Sequence(request.Layout.Sheets, request.ManualCopies, request.Collate, request.Duplex != DuplexMode.None);
        if (sides.Count == 0) return new PrintResult(0, 0);

        IntPtr dc;
        unsafe
        {
            fixed (byte* dm = request.DevMode.Bytes)
                dc = PrintNative.CreateDC(null, request.PrinterName, null, (IntPtr)dm);
        }
        if (dc == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Der Drucker konnte nicht angesprochen werden.");

        bool started = false, finished = false;
        try
        {
            var geometry = Printers.ReadGeometry(dc);
            StartDocument(dc, request);
            started = true;

            int failed = 0;
            for (int i = 0; i < sides.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                progress?.Report((i, sides.Count));
                var side = sides[i];
                failed += await PdfiumThread.InvokeAsync(() => PrintSide(dc, doc, side, geometry, request));
            }
            progress?.Report((sides.Count, sides.Count));

            await PdfiumThread.InvokeAsync(() =>
            {
                if (PrintNative.EndDoc(dc) <= 0)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Der Druckauftrag konnte nicht abgeschlossen werden.");
                return 0;
            });
            finished = true;
            return new PrintResult(sides.Count, failed);
        }
        finally
        {
            if (started && !finished)
                await PdfiumThread.InvokeAsync(() => PrintNative.AbortDoc(dc));
            PrintNative.DeleteDC(dc);
        }
    }

    private static void StartDocument(IntPtr dc, PrintRequest request)
    {
        IntPtr name = Marshal.StringToHGlobalUni(request.DocumentName);
        IntPtr output = request.OutputFile != null ? Marshal.StringToHGlobalUni(request.OutputFile) : IntPtr.Zero;
        try
        {
            var info = new PrintNative.DOCINFOW
            {
                cbSize = Marshal.SizeOf<PrintNative.DOCINFOW>(),
                lpszDocName = name,
                lpszOutput = output,
            };
            if (PrintNative.StartDoc(dc, ref info) <= 0)
            {
                int error = Marshal.GetLastWin32Error();
                if (error == ERROR_CANCELLED) throw new OperationCanceledException();
                throw new Win32Exception(error, "Der Druckauftrag konnte nicht gestartet werden.");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(name);
            if (output != IntPtr.Zero) Marshal.FreeHGlobal(output);
        }
    }

    /// <summary>Prints one side. Returns the number of pages that could not be rendered. Runs on the PDFium thread.</summary>
    private static int PrintSide(IntPtr dc, PdfiumDocument doc, PrintSheet? sheet, PaperGeometry g, PrintRequest request)
    {
        if (PrintNative.StartPage(dc) <= 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Die Seite konnte nicht an den Drucker gesendet werden.");

        int failed = 0;
        if (sheet != null)
        {
            foreach (var p in sheet.Pages)
            {
                // Points on the paper -> device pixels relative to the printable area (the DC origin).
                int x0 = (int)Math.Round(p.Target.Left * g.DpiX / 72.0) - g.OffsetX;
                int y0 = (int)Math.Round(p.Target.Top * g.DpiY / 72.0) - g.OffsetY;
                int x1 = (int)Math.Round(p.Target.Right * g.DpiX / 72.0) - g.OffsetX;
                int y1 = (int)Math.Round(p.Target.Bottom * g.DpiY / 72.0) - g.OffsetY;
                int w = x1 - x0, h = y1 - y0;
                if (w <= 0 || h <= 0) continue;

                int saved = PrintNative.SaveDC(dc);
                PrintNative.IntersectClipRect(dc, x0, y0, x1, y1);
                bool ok;
                if (request.AsImage)
                {
                    double dpi = Math.Min(request.ImageDpi, Math.Max(g.DpiX, g.DpiY));
                    double bw = w * dpi / g.DpiX, bh = h * dpi / g.DpiY;
                    if (bw * bh > MaxImagePixels)
                    {
                        double k = Math.Sqrt(MaxImagePixels / (bw * bh));
                        bw *= k; bh *= k;
                    }
                    ok = doc.PrintPageAsImage(dc, p.PageIndex, x0, y0, w, h, p.Rotation, request.Grayscale,
                        Math.Max(1, (int)Math.Round(bw)), Math.Max(1, (int)Math.Round(bh)));
                }
                else
                {
                    ok = doc.PrintPage(dc, p.PageIndex, x0, y0, w, h, p.Rotation, request.Grayscale);
                }
                if (saved != 0) PrintNative.RestoreDC(dc, saved);
                if (!ok) failed++;

                if (request.PageBorder) DrawBorder(dc, x0, y0, x1, y1, g.DpiX);
            }
        }

        if (PrintNative.EndPage(dc) <= 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Die Seite konnte nicht an den Drucker gesendet werden.");
        return failed;
    }

    private static void DrawBorder(IntPtr dc, int x0, int y0, int x1, int y1, int dpi)
    {
        IntPtr pen = PrintNative.CreatePen(PrintNative.PS_SOLID, Math.Max(1, dpi / 200), 0x000000);
        if (pen == IntPtr.Zero) return;
        IntPtr oldPen = PrintNative.SelectObject(dc, pen);
        IntPtr oldBrush = PrintNative.SelectObject(dc, PrintNative.GetStockObject(PrintNative.NULL_BRUSH));
        PrintNative.Rectangle(dc, x0, y0, x1, y1);
        PrintNative.SelectObject(dc, oldBrush);
        PrintNative.SelectObject(dc, oldPen);
        PrintNative.DeleteObject(pen);
    }
}
