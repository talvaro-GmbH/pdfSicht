using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using PdfSicht.Pdfium;
using PdfSicht.Printing;

/// <summary>
/// Print tests: page ranges, layout and copy sequencing (pure logic), and real print jobs sent
/// to "Microsoft Print to PDF" with an output file, whose result is loaded and checked again.
/// No other printer is ever used.
/// </summary>
internal static class PrintTests
{
    public const string PdfPrinter = "Microsoft Print to PDF";

    private static Action<bool, string> _check = null!;

    public static async Task Run(string dir, Action<bool, string> check)
    {
        _check = check;
        Console.WriteLine("print: page ranges");
        RangeTests();
        Console.WriteLine("print: layout");
        LayoutTests();
        Console.WriteLine("print: sequence");
        SequenceTests();
        Console.WriteLine("print: permissions");
        await PermissionTests(dir);
        Console.WriteLine("print: query every installed printer (read-only, nothing is printed)");
        await QueryAllPrinters();
        Console.WriteLine("print: jobs (" + PdfPrinter + ")");
        await JobTests(dir);
    }

    private static async Task QueryAllPrinters()
    {
        var names = await Task.Run(Printers.GetPrinterNames);
        Check(names.Count > 0, $"{names.Count} printer(s) found, default '{Printers.GetDefaultPrinterName()}'");
        foreach (var name in names)
        {
            try
            {
                var sw = Stopwatch.StartNew();
                var info = await Task.Run(() => Printers.Query(name));
                var dm = info.DefaultDevMode.Clone();
                dm.Landscape = false;
                var p = await Task.Run(() => Printers.GetGeometry(name, Printers.Merge(name, dm)));
                dm.Landscape = true;
                var l = await Task.Run(() => Printers.GetGeometry(name, Printers.Merge(name, dm)));
                Check(p.Width > 50 && p.Height > 50 && p.Printable.Width > 0 && (l.IsLandscape || !dm.HasOrientation),
                    $"'{name}': {info.Papers.Count} papers, duplex {info.SupportsDuplex}, color {info.SupportsColor}, copies {info.MaxCopies}, " +
                    $"collate {info.SupportsCollate}, to file {info.PrintsToFile}, paper {p.Width:0}x{p.Height:0} pt, " +
                    $"margins {p.Printable.X:0.#}/{p.Printable.Y:0.#} pt, {p.DpiX} dpi ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex)
            {
                // A printer that is offline or misconfigured must only produce a clean error.
                Check(ex is System.ComponentModel.Win32Exception or InvalidOperationException, $"'{name}': not available, clean error: {ex.Message}");
            }
        }
    }

    private static void Check(bool ok, string what) => _check(ok, what);

    private static List<int>? Parse(string s, int count) => PrintLayout.ParsePageRange(s, count, out _);
    private static bool Eq(IEnumerable<int>? actual, params int[] expected) => actual != null && actual.SequenceEqual(expected);

    // ------------------------------------------------------------------ pure logic

    private static void RangeTests()
    {
        Check(Eq(Parse("1-3, 5", 10), 0, 1, 2, 4), "range '1-3, 5'");
        Check(Eq(Parse("8-", 10), 7, 8, 9), "open end '8-'");
        Check(Eq(Parse("-2", 10), 0, 1), "open start '-2'");
        Check(Eq(Parse("3-1", 10), 2, 1, 0), "descending '3-1'");
        Check(Eq(Parse(" 2 ; 4 – 5 ", 10), 1, 3, 4), "semicolon, spaces, en dash");
        Check(Eq(Parse("1,1", 10), 0, 0), "duplicates kept '1,1'");
        foreach (var bad in new[] { "0", "11", "a", "", " , ", "1--2", "-", "1-2-3", "2.5", "+3" })
            Check(Parse(bad, 10) == null, $"invalid '{bad}' rejected");
        PrintLayout.ParsePageRange("12", 10, out var err);
        Check(err != null && err.Contains("10 Seiten"), $"error names page count: {err}");

        var all = Enumerable.Range(0, 6).ToList();
        Check(Eq(PrintLayout.ApplySubset(all, PageSubset.Odd, false), 0, 2, 4), "odd page numbers 1,3,5");
        Check(Eq(PrintLayout.ApplySubset(all, PageSubset.Even, false), 1, 3, 5), "even page numbers 2,4,6");
        Check(Eq(PrintLayout.ApplySubset(all, PageSubset.Even, true), 5, 3, 1), "even, reversed");
    }

    private static readonly Size A4 = new(595.28, 841.89), A4Landscape = new(841.89, 595.28), A5 = new(420, 595), A3 = new(842, 1191);

    private static bool Near(double a, double b, double tol = 0.6) => Math.Abs(a - b) <= tol;

    private static bool Inside(Rect outer, Rect inner) =>
        inner.Left >= outer.Left - 0.01 && inner.Top >= outer.Top - 0.01 && inner.Right <= outer.Right + 0.01 && inner.Bottom <= outer.Bottom + 0.01;

    private static void LayoutTests()
    {
        // A4 paper with 1/4" margins
        var p = PaperGeometry.FromPoints(A4.Width, A4.Height, 18);
        var l = PaperGeometry.FromPoints(A4.Height, A4.Width, 18);
        Check(Near(p.Printable.Width, A4.Width - 36) && Near(p.Printable.X, 18), "geometry: printable area");

        PagePlacement One(Size page, PrintLayoutOptions o, out bool landscape)
        {
            var r = PrintLayout.Build(_ => page, new[] { 0 }, o, p, l);
            landscape = r.Landscape;
            return r.Sheets.Single().Pages.Single();
        }

        var fit = One(A5, new PrintLayoutOptions { Scaling = PageScaling.Fit }, out _);
        Check(Near(fit.Target.Width, A4.Width - 36) && Near(fit.Target.X, 18) && fit.Rotation == 0, $"fit: A5 enlarged to printable width ({fit.Target})");
        Check(Near(fit.Target.Y + fit.Target.Height / 2, A4.Height / 2), "fit: centred vertically");

        var actual = One(A5, new PrintLayoutOptions { Scaling = PageScaling.ActualSize }, out _);
        Check(Near(actual.Target.Width, 420) && Near(actual.Target.X, (A4.Width - 420) / 2), $"actual size: A5 at 100 %, centred ({actual.Target})");

        var shrinkSmall = One(A5, new PrintLayoutOptions { Scaling = PageScaling.ShrinkOversized }, out _);
        Check(Near(shrinkSmall.Target.Width, 420), "shrink: small page stays 100 %");
        var shrinkBig = One(A3, new PrintLayoutOptions { Scaling = PageScaling.ShrinkOversized }, out _);
        Check(Inside(p.Printable, shrinkBig.Target) && Near(shrinkBig.Target.Width, p.Printable.Width, 0.05), $"shrink: A3 fits into printable area ({shrinkBig.Target})");

        var custom = One(A4, new PrintLayoutOptions { Scaling = PageScaling.Custom, CustomScale = 0.5 }, out _);
        Check(Near(custom.Target.Width, A4.Width / 2) && Near(custom.Target.X, A4.Width / 4), "custom 50 %");

        var actualA4 = One(A4, new PrintLayoutOptions { Scaling = PageScaling.ActualSize }, out _);
        Check(Near(actualA4.Target.X, 0) && Near(actualA4.Target.Width, A4.Width), "actual size A4 on A4 keeps original position");

        var rotated = One(A4Landscape, new PrintLayoutOptions(), out bool land1);
        Check(!land1 && rotated.Rotation == PrintLayout.AutoRotation && rotated.Target.Height > rotated.Target.Width,
            "auto: landscape page turned onto portrait paper");
        var noRotate = One(A4Landscape, new PrintLayoutOptions { Orientation = OrientationMode.Portrait }, out _);
        Check(noRotate.Rotation == 0 && noRotate.Target.Width > noRotate.Target.Height, "portrait: landscape page not turned (shrunk)");
        var landscape = One(A4Landscape, new PrintLayoutOptions { Orientation = OrientationMode.Landscape }, out bool land2);
        Check(land2 && landscape.Rotation == 0, "landscape: landscape paper, page not turned");

        // Several pages per sheet
        var two = PrintLayout.Build(_ => A4, new[] { 0, 1, 2 }, new PrintLayoutOptions { PagesPerSheet = 2 }, p, l);
        Check(two.Landscape && two.Sheets.Count == 2 && two.Sheets[0].Pages.Count == 2 && two.Sheets[1].Pages.Count == 1,
            "2 per sheet: landscape paper, 3 pages -> 2 sheets");
        var s0 = two.Sheets[0].Pages;
        Check(s0[0].Target.Right <= s0[1].Target.Left && s0[0].PageIndex == 0 && s0[1].PageIndex == 1, "2 per sheet: side by side, in order");
        Check(s0.All(x => Inside(l.Printable, x.Target)), "2 per sheet: inside printable area");

        var four = PrintLayout.Build(_ => A4, Enumerable.Range(0, 5).ToList(), new PrintLayoutOptions { PagesPerSheet = 4 }, p, l);
        var f = four.Sheets[0].Pages;
        Check(!four.Landscape && four.Sheets.Count == 2, "4 per sheet: portrait paper, 5 pages -> 2 sheets");
        Check(f[0].Target.Right <= f[1].Target.Left && Near(f[0].Target.Top, f[1].Target.Top) && f[2].Target.Top >= f[0].Target.Bottom,
            "4 per sheet: reading order (Z)");
        var mixed = PrintLayout.Build(i => i == 1 ? A4Landscape : A4, new[] { 0, 1 }, new PrintLayoutOptions { PagesPerSheet = 2 }, p, l);
        Check(mixed.Sheets[0].Pages[1].Rotation == PrintLayout.AutoRotation, "2 per sheet: landscape page turned into portrait cell");
    }

    private static void SequenceTests()
    {
        // Distinct page lists: PrintSheet is a record, sheets with the same list would be equal.
        var a = new PrintSheet(new PagePlacement[0]);
        var b = new PrintSheet(new PagePlacement[0]);
        var c = new PrintSheet(new PagePlacement[0]);
        var sheets = new[] { a, b, c };
        string Names(List<PrintSheet?> s) => string.Concat(s.Select(x =>
            ReferenceEquals(x, a) ? "A" : ReferenceEquals(x, b) ? "B" : ReferenceEquals(x, c) ? "C" : "_"));

        Check(Names(PrintJob.Sequence(sheets, 1, true, false)) == "ABC", "1 copy");
        Check(Names(PrintJob.Sequence(sheets, 2, true, false)) == "ABCABC", "2 copies collated");
        Check(Names(PrintJob.Sequence(sheets, 2, false, false)) == "AABBCC", "2 copies uncollated");
        Check(Names(PrintJob.Sequence(sheets, 2, true, true)) == "ABC_ABC", "2 copies collated duplex: blank back side between copies");
        Check(Names(PrintJob.Sequence(sheets, 2, false, true)) == "ABABC_C", $"2 copies uncollated duplex ({Names(PrintJob.Sequence(sheets, 2, false, true))})");
        Check(Names(PrintJob.Sequence(new[] { a, b }, 2, true, true)) == "ABAB", "even sheet count: no blanks");
    }

    private static async Task PermissionTests(string dir)
    {
        async Task<PrintPermission> Perm(string file)
        {
            var data = File.ReadAllBytes(Path.Combine(dir, file));
            var d = await PdfiumThread.InvokeAsync(() => PdfiumDocument.Load(data, null));
            var perm = d.PrintPermission;
            await PdfiumThread.InvokeAsync(() => { d.Dispose(); return 0; });
            return perm;
        }
        Check(await Perm("mehrseitig.pdf") == PrintPermission.Allowed, "unencrypted: printing allowed");
        Check(await Perm("keindruck.pdf") == PrintPermission.Denied, "no print permission detected");
        Check(await Perm("druck_niedrig.pdf") == PrintPermission.LowResolution, "low-resolution-only permission detected");
    }

    // ------------------------------------------------------------------ real print jobs

    private static async Task JobTests(string dir)
    {
        if (!Printers.GetPrinterNames().Contains(PdfPrinter))
        {
            Console.WriteLine("  (skipped: printer not installed)");
            return;
        }

        var info = Printers.Query(PdfPrinter);
        Check(info.PrintsToFile && info.OutputFileType?.Extension == ".pdf", $"print-to-file printer detected (port '{info.PortName}', driver '{info.DriverName}')");
        string devName = System.Text.Encoding.Unicode.GetString(info.DefaultDevMode.Bytes, 0, 64).TrimEnd('\0');
        Check(devName == PdfPrinter && BitConverter.ToUInt16(info.DefaultDevMode.Bytes, 68) == 220, "DEVMODE layout (name, dmSize)");
        Check(info.Papers.Any(x => x.Id == 9 && Near(x.SizeMm.Width, 210, 1)), "paper list contains A4 (210 mm)");

        var portraitDm = info.DefaultDevMode.Clone();
        portraitDm.PaperSize = 9;
        portraitDm.Landscape = false;
        portraitDm = Printers.Merge(PdfPrinter, portraitDm);
        var landscapeDm = portraitDm.Clone();
        landscapeDm.Landscape = true;
        landscapeDm = Printers.Merge(PdfPrinter, landscapeDm);
        Check(portraitDm.PaperSize == 9 && !portraitDm.Landscape && landscapeDm.Landscape, "DEVMODE settings survive driver merge");
        var gp = Printers.GetGeometry(PdfPrinter, portraitDm);
        var gl = Printers.GetGeometry(PdfPrinter, landscapeDm);
        Check(Near(gp.Width, 595, 3) && Near(gp.Height, 842, 3) && gl.IsLandscape, $"geometry A4 {gp.Width:0}x{gp.Height:0} pt, printable {gp.Printable}");

        string outDir = Path.Combine(Path.GetTempPath(), "PdfSichtPrintTest");
        Directory.CreateDirectory(outDir);

        async Task<PdfiumDocument?> PrintAndLoad(string file, string name, IReadOnlyList<int> pages, PrintLayoutOptions options,
            Func<PrintRequest, PrintRequest>? adjust = null, int? expectPages = null)
        {
            var data = File.ReadAllBytes(Path.Combine(dir, file));
            var doc = await PdfiumThread.InvokeAsync(() => PdfiumDocument.Load(data, null));
            string output = Path.Combine(outDir, name + ".pdf");
            if (File.Exists(output)) File.Delete(output);
            try
            {
                var layout = PrintLayout.Build(doc.GetPageSize, pages, options, gp, gl);
                var request = new PrintRequest
                {
                    PrinterName = PdfPrinter,
                    DevMode = layout.Landscape ? landscapeDm : portraitDm,
                    Layout = layout,
                    DocumentName = name,
                    OutputFile = output,
                };
                if (adjust != null) request = adjust(request);
                var sw = Stopwatch.StartNew();
                var result = await PrintJob.RunAsync(doc, request, null, CancellationToken.None);
                Check(result.FailedPages == 0, $"{name}: job sent ({result.SheetsPrinted} sides, {sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex)
            {
                Check(false, $"{name}: job failed: {ex.Message}");
                return null;
            }
            finally
            {
                await PdfiumThread.InvokeAsync(() => { doc.Dispose(); return 0; });
            }
            var printed = await WaitForOutput(output);
            Check(printed != null, $"{name}: output file written and readable");
            if (printed != null && expectPages is { } n)
                Check(printed.PageCount == n, $"{name}: {printed.PageCount} printed pages (expected {n})");
            return printed;
        }

        async Task<BitmapSource?> RenderOut(PdfiumDocument d, int page, double scale = 2)
        {
            var s = d.GetPageSize(page);
            int w = (int)Math.Round(s.Width * scale), h = (int)Math.Round(s.Height * scale);
            return await PdfiumThread.InvokeAsync(() => d.Render(page, w, h, new Int32Rect(0, 0, w, h), 0));
        }

        async Task Done(PdfiumDocument? d)
        {
            if (d != null) await PdfiumThread.InvokeAsync(() => { d.Dispose(); return 0; });
        }

        string snapDir = Environment.GetEnvironmentVariable("HARNESS_OUT") ?? ".";

        // 1) Vector print of three pages, incl. a page with /Rotate 90 (auto-turned onto portrait paper)
        var o1 = await PrintAndLoad("mehrseitig.pdf", "vektor_1-3", new[] { 0, 1, 2 }, new PrintLayoutOptions(), expectPages: 3);
        if (o1 != null)
        {
            var size = o1.GetPageSize(0);
            Check(Near(size.Width, 595, 3) && Near(size.Height, 842, 3), $"vector: printed page is A4 portrait ({size.Width:0}x{size.Height:0})");
            var b1 = await RenderOut(o1, 0);
            if (b1 != null) Program.Save(b1, Path.Combine(snapDir, "print_vektor_p1.png"));
            Check(b1 != null && Enumerable.Range(30, 30).Any(x => Program.IsReddish(b1, x, 600)), "vector: red frame printed");
            Check(b1 != null && Program.CountDark(b1, new Int32Rect(110, 300, 800, 700)) > 2000, "vector: text printed");
            var b3 = await RenderOut(o1, 2);
            if (b3 != null) Program.Save(b3, Path.Combine(snapDir, "print_vektor_p3_gedreht.png"));
            Check(Near(o1.GetPageSize(2).Width, 595, 3) && b3 != null && Program.CountDark(b3, new Int32Rect(0, 0, b3.PixelWidth, b3.PixelHeight)) > 2000,
                "vector: rotated landscape page printed on portrait paper");
            // Page 3 is a portrait page with /Rotate 90; turned back counter-clockwise it is upright
            // again: text lines start at the left (x = 60 pt) and end well before the right edge.
            Check(b3 != null && Program.CountDark(b3, new Int32Rect(100, 0, 150, b3.PixelHeight)) > 3 * Program.CountDark(b3, new Int32Rect(b3.PixelWidth - 250, 0, 150, b3.PixelHeight)),
                "vector: /Rotate 90 page turned counter-clockwise (upright again)");
        }
        await Done(o1);

        // 2) Form fields (flattened for printing)
        var o2 = await PrintAndLoad("formular.pdf", "formular_vektor", new[] { 0 }, new PrintLayoutOptions { Scaling = PageScaling.ActualSize }, expectPages: 1);
        if (o2 != null)
        {
            var b = await RenderOut(o2, 0);
            if (b != null) Program.Save(b, Path.Combine(snapDir, "print_formular.png"));
            Check(b != null && Program.CountDark(b, new Int32Rect(120, 240, 600, 50)) > 50, "vector: form field value printed");
        }
        await Done(o2);

        // 3) Print as image (with form)
        var o3 = await PrintAndLoad("formular.pdf", "formular_bild", new[] { 0 }, new PrintLayoutOptions { Scaling = PageScaling.ActualSize },
            r => r with { AsImage = true, ImageDpi = 150 }, expectPages: 1);
        if (o3 != null)
        {
            var b = await RenderOut(o3, 0);
            if (b != null) Program.Save(b, Path.Combine(snapDir, "print_formular_bild.png"));
            Check(b != null && Program.CountDark(b, new Int32Rect(120, 240, 600, 50)) > 50, "image: form field value printed");
        }
        await Done(o3);

        // 4) 4 pages per sheet + border: 8 pages -> 2 sheets
        var o4 = await PrintAndLoad("mehrseitig.pdf", "4_pro_blatt", Enumerable.Range(0, 8).ToList(), new PrintLayoutOptions { PagesPerSheet = 4 },
            r => r with { PageBorder = true }, expectPages: 2);
        if (o4 != null)
        {
            var b = await RenderOut(o4, 0, 1);
            if (b != null) Program.Save(b, Path.Combine(snapDir, "print_4_pro_blatt.png"));
            // four page frames: red pixels in every quadrant
            bool Red(int x0, int y0) => b != null && Enumerable.Range(0, 120).Any(i => Program.IsReddish(b, x0 + i, y0 + 80) || Program.IsReddish(b, x0 + 80, y0 + i));
            Check(Red(0, 0) && Red(b!.PixelWidth / 2, 0) && Red(0, b.PixelHeight / 2) && Red(b.PixelWidth / 2, b.PixelHeight / 2), "4 per sheet: a page in every quadrant");
        }
        await Done(o4);

        // 5) Copies made by PdfSicht (uncollated): pages 1-2, 2 copies -> 1,1,2,2
        var o5 = await PrintAndLoad("mehrseitig.pdf", "kopien", new[] { 0, 1 }, new PrintLayoutOptions(),
            r => r with { ManualCopies = 2, Collate = false }, expectPages: 4);
        await Done(o5);

        // 6) Grayscale
        var gray = portraitDm.Clone();
        gray.Color = false;
        gray = Printers.Merge(PdfPrinter, gray);
        var o6 = await PrintAndLoad("mehrseitig.pdf", "graustufen", new[] { 0 }, new PrintLayoutOptions(),
            r => r with { Grayscale = true, DevMode = gray }, expectPages: 1);
        if (o6 != null)
        {
            var b = await RenderOut(o6, 0);
            if (b != null) Program.Save(b, Path.Combine(snapDir, "print_graustufen.png"));
            Check(b != null && !Enumerable.Range(0, b.PixelWidth / 2).Any(x => Program.IsReddish(b, x, 600))
                  && Program.CountDark(b, new Int32Rect(110, 300, 800, 700)) > 2000, "grayscale: no red, text still printed");
        }
        await Done(o6);

        // 7) Large page shrunk onto A4 (A0 poster)
        var o7 = await PrintAndLoad("plakat_a0.pdf", "plakat", new[] { 0 }, new PrintLayoutOptions(), expectPages: 1);
        if (o7 != null)
        {
            var b = await RenderOut(o7, 0, 1);
            Check(b != null && Program.CountDark(b, new Int32Rect(0, 0, b.PixelWidth, b.PixelHeight)) > 500, "A0 poster shrunk onto A4");
        }
        await Done(o7);

        // 8) Cancelled before the first page: OperationCanceledException, job aborted
        {
            var data = File.ReadAllBytes(Path.Combine(dir, "mehrseitig.pdf"));
            var doc = await PdfiumThread.InvokeAsync(() => PdfiumDocument.Load(data, null));
            var layout = PrintLayout.Build(doc.GetPageSize, new[] { 0 }, new PrintLayoutOptions(), gp, gl);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            bool cancelled = false;
            try
            {
                await PrintJob.RunAsync(doc, new PrintRequest
                {
                    PrinterName = PdfPrinter, DevMode = portraitDm, Layout = layout, DocumentName = "abbruch",
                    OutputFile = Path.Combine(outDir, "abbruch.pdf"),
                }, null, cts.Token);
            }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled, "cancelled job throws OperationCanceledException");
            await PdfiumThread.InvokeAsync(() => { doc.Dispose(); return 0; });
        }
    }

    /// <summary>The spooler writes the file after EndDoc, asynchronously: wait until it can be loaded.</summary>
    public static async Task<PdfiumDocument?> WaitForOutput(string path, int timeoutMs = 60000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (File.Exists(path))
            {
                try
                {
                    var data = File.ReadAllBytes(path);
                    if (data.Length > 0)
                        return await PdfiumThread.InvokeAsync(() => PdfiumDocument.Load(data, null));
                }
                catch (IOException) { /* still being written */ }
                catch (PdfLoadException) { /* incomplete */ }
            }
            await Task.Delay(250);
        }
        return null;
    }
}
