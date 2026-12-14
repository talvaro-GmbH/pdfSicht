using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using PdfSicht;
using PdfSicht.Pdfium;

/// <summary>
/// Test harness: drives the real PdfSicht main window inside this process and writes
/// snapshots of its own window (RenderTargetBitmap), plus engine/registry checks.
///
/// Environment:
///   HARNESS_MODE   = ui | unit
///   HARNESS_OUT    = output directory for snapshots
///   HARNESS_SCRIPT = steps separated by ';' (ui mode), e.g. "open:C:\a.pdf;wait:800;snap:start"
/// </summary>
internal static class Program
{
    private static int _failures;

    [STAThread]
    private static int Main()
    {
        string mode = Environment.GetEnvironmentVariable("HARNESS_MODE") ?? "ui";
        WindowPlacementStore.Enabled = false; // fixed window size for snapshots; keep the user's saved position
        PdfSicht.Printing.PrintSettingsStore.Enabled = false; // neither use nor overwrite the user's print settings
        var app = new App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        app.Startup += async (_, _) =>
        {
            await Task.Yield(); // let App.OnStartup create the main window
            try
            {
                if (mode == "unit") await RunUnitTests();
                else await RunScript((MainWindow)app.MainWindow);
            }
            catch (Exception ex)
            {
                Fail("Unhandled: " + ex);
            }
            app.Shutdown(_failures == 0 ? 0 : 1);
        };
        int code = app.Run();
        Console.WriteLine(_failures == 0 ? "HARNESS: OK" : $"HARNESS: {_failures} FAILURE(S)");
        return code;
    }

    private static void Check(bool condition, string what)
    {
        Console.WriteLine((condition ? "  ok   " : "  FAIL ") + what);
        if (!condition) _failures++;
    }

    private static void Fail(string what)
    {
        Console.WriteLine("  FAIL " + what);
        _failures++;
    }

    // ------------------------------------------------------------------ UI script

    private static async Task RunScript(MainWindow w)
    {
        string outDir = Environment.GetEnvironmentVariable("HARNESS_OUT") ?? Path.GetTempPath();
        string script = Environment.GetEnvironmentVariable("HARNESS_SCRIPT") ?? "";
        Directory.CreateDirectory(outDir);

        w.Left = -6000; // keep the window off-screen
        w.Top = 0;
        w.Width = 1000;
        w.Height = 800;
        await Task.Delay(300);

        var view = w.View;
        PrintWindow? dlg = null;
        foreach (var raw in script.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var step = raw.Trim();
            int colon = step.IndexOf(':');
            string cmd = colon < 0 ? step : step[..colon];
            string arg = colon < 0 ? "" : step[(colon + 1)..];
            Console.WriteLine("> " + step);
            switch (cmd)
            {
                case "open":
                    var sw = Stopwatch.StartNew();
                    await w.OpenFileAsync(arg);
                    Console.WriteLine($"  opened in {sw.ElapsedMilliseconds} ms");
                    break;
                case "wait": await Task.Delay(int.Parse(arg, CultureInfo.InvariantCulture)); break;
                case "snap": Snap(w, Path.Combine(outDir, arg + ".png")); break;
                case "zoom": view.SetZoom(double.Parse(arg, CultureInfo.InvariantCulture)); break;
                case "fitwidth": view.SetZoomMode(ZoomMode.FitWidth); break;
                case "fitpage": view.SetZoomMode(ZoomMode.FitPage); break;
                case "page": view.GoToPage(int.Parse(arg, CultureInfo.InvariantCulture) - 1); break;
                case "next": view.NextPage(); break;
                case "rotate": view.Rotate(clockwise: true); break;
                case "scrollby":
                    {
                        var sv = FindChild<ScrollViewer>(view)!;
                        sv.ScrollToVerticalOffset(sv.VerticalOffset + double.Parse(arg, CultureInfo.InvariantCulture));
                        break;
                    }
                case "scrollx":
                    {
                        var sv = FindChild<ScrollViewer>(view)!;
                        sv.ScrollToHorizontalOffset(double.Parse(arg, CultureInfo.InvariantCulture));
                        break;
                    }
                case "end": view.GoToEnd(); break;
                case "scrollend": FindChild<ScrollViewer>(view)!.ScrollToBottom(); break;
                case "resize":
                    {
                        var parts = arg.Split('x');
                        w.Width = double.Parse(parts[0], CultureInfo.InvariantCulture);
                        w.Height = double.Parse(parts[1], CultureInfo.InvariantCulture);
                        break;
                    }
                case "copy": // copy:src|dst  (simulates another program overwriting the file)
                    {
                        var parts = arg.Split('|');
                        File.Copy(parts[0], parts[1], overwrite: true);
                        break;
                    }
                case "touch":
                    File.SetLastWriteTime(arg, DateTime.Now);
                    break;
                case "expect": // expect:key=value
                    {
                        var kv = arg.Split('=', 2);
                        string actual = kv[0] switch
                        {
                            "pages" => view.PageCount.ToString(CultureInfo.InvariantCulture),
                            "page" => (view.CurrentPage + 1).ToString(CultureInfo.InvariantCulture),
                            "zoom" => Math.Round(view.Zoom * 100).ToString(CultureInfo.InvariantCulture),
                            "mode" => view.ZoomMode.ToString(),
                            "title" => w.Title,
                            "status" => w.StatusText.Text,
                            "pagebox" => w.PageBox.Text,
                            "message" => w.MessagePanel.Visibility == Visibility.Visible ? w.MessageTitle.Text : "",
                            "empty" => (w.EmptyState.Visibility == Visibility.Visible).ToString(),
                            "hscroll" => (FindChild<ScrollViewer>(view)!.ScrollableWidth > 0.5).ToString(),
                            _ => "?",
                        };
                        bool ok = kv[1].StartsWith('~') ? actual.Contains(kv[1][1..], StringComparison.Ordinal) : actual == kv[1];
                        Check(ok, $"{kv[0]} = '{actual}' (expected '{kv[1]}')");
                        break;
                    }
                case "state":
                    {
                        var sv = FindChild<ScrollViewer>(view)!;
                        Console.WriteLine($"  page {view.CurrentPage + 1}/{view.PageCount} zoom {view.Zoom:0.###} mode {view.ZoomMode} " +
                                          $"offset {sv.HorizontalOffset:0},{sv.VerticalOffset:0} extent {sv.ExtentWidth:0}x{sv.ExtentHeight:0} " +
                                          $"viewport {sv.ViewportWidth:0}x{sv.ViewportHeight:0} status '{w.StatusText.Text}' " +
                                          $"mem {GC.GetTotalMemory(false) / 1048576} MB managed, {Process.GetCurrentProcess().PrivateMemorySize64 / 1048576} MB private");
                        break;
                    }
                case "printdlg": // opens the print dialog (non-modal, off-screen) with "Microsoft Print to PDF"
                    {
                        var cur = view.Document!;
                        var pd = await PdfiumThread.InvokeAsync(() => PdfiumDocument.Load(cur.Data, cur.Password));
                        dlg = new PrintWindow(pd, view.CurrentPage, Path.GetFileName(w.FilePath ?? "test.pdf"))
                        {
                            Owner = w, WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = 0,
                        };
                        dlg.Show();
                        await dlg.PrinterReady; // whatever printer is the default: only queried, never printed to
                        await dlg.SelectPrinterAsync(PrintTests.PdfPrinter);
                        await Task.Delay(300); // preview renders
                        break;
                    }
                case "dlgset": // dlgset:key=value
                    {
                        var kv = arg.Split('=', 2);
                        var d = dlg!;
                        switch (kv[0])
                        {
                            case "range": d.RangeBox.Text = kv[1]; break;
                            case "all": d.AllPagesRadio.IsChecked = true; break;
                            case "current": d.CurrentPageRadio.IsChecked = true; break;
                            case "copies": d.CopiesBox.Text = kv[1]; break;
                            case "collate": d.CollateBox.IsChecked = kv[1] == "1"; Click(d.CollateBox); break;
                            case "gray": d.GrayscaleBox.IsChecked = kv[1] == "1"; Click(d.GrayscaleBox); break;
                            case "border": d.BorderBox.IsChecked = kv[1] == "1"; Click(d.BorderBox); break;
                            case "reverse": d.ReverseBox.IsChecked = kv[1] == "1"; Click(d.ReverseBox); break;
                            case "subset": d.SubsetBox.SelectedIndex = int.Parse(kv[1], CultureInfo.InvariantCulture); break;
                            case "persheet": d.PerSheetBox.SelectedIndex = Array.IndexOf(PdfSicht.Printing.PrintLayout.PagesPerSheetChoices, int.Parse(kv[1], CultureInfo.InvariantCulture)); break;
                            case "scaling": d.ScalingBox.SelectedIndex = int.Parse(kv[1], CultureInfo.InvariantCulture); break;
                            case "scale": d.CustomScaleBox.Text = kv[1]; break;
                            case "orientation": d.OrientationBox.SelectedIndex = int.Parse(kv[1], CultureInfo.InvariantCulture); break;
                            case "sheet": for (int i = 0; i < int.Parse(kv[1], CultureInfo.InvariantCulture); i++) d.NextSheetButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); break;
                            default: Fail("unknown dialog setting " + kv[0]); break;
                        }
                        await Task.Delay(250);
                        break;
                    }
                case "dlgexpect": // dlgexpect:key=value (~ = contains)
                    {
                        var kv = arg.Split('=', 2);
                        var d = dlg!;
                        string actual = kv[0] switch
                        {
                            "sheets" => d.SheetCount.ToString(CultureInfo.InvariantCulture),
                            "error" => d.ErrorMessage,
                            "canprint" => d.CanPrint.ToString(),
                            "summary" => d.SummaryText.Text,
                            "sheettext" => d.SheetText.Text,
                            "landscape" => (d.Layout?.Landscape ?? false).ToString(),
                            "printer" => (d.PrinterBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "",
                            "thumbs" => CountImages(d.PaperCanvas).ToString(CultureInfo.InvariantCulture),
                            "asimage" => $"{d.AsImageBox.IsChecked}/{d.AsImageBox.IsEnabled}",
                            "gray" => $"{d.GrayscaleBox.IsChecked}/{d.GrayscaleBox.IsEnabled}",
                            "duplex" => $"{d.DuplexBox.SelectedIndex}/{d.DuplexBox.IsEnabled}",
                            "permission" => d.PermissionText.Visibility == Visibility.Visible ? d.PermissionText.Text : "",
                            _ => "?",
                        };
                        bool ok = kv[1].StartsWith('~') ? actual.Contains(kv[1][1..], StringComparison.Ordinal) : actual == kv[1];
                        Check(ok, $"dialog {kv[0]} = '{actual}' (expected '{kv[1]}')");
                        break;
                    }
                case "dlgsnap": Snap(dlg!, Path.Combine(outDir, arg + ".png")); break;
                case "dlgprint": // dlgprint:file.pdf|expectedPages  (only ever to "Microsoft Print to PDF")
                    {
                        var parts = arg.Split('|');
                        var d = dlg!;
                        if ((d.PrinterBox.SelectedItem as ComboBoxItem)?.Tag as string != PrintTests.PdfPrinter)
                        {
                            Fail("refusing to print: selected printer is not " + PrintTests.PdfPrinter);
                            break;
                        }
                        string file = Path.GetFullPath(parts[0]);
                        if (File.Exists(file)) File.Delete(file);
                        d.OutputFileOverride = file;
                        var sw2 = Stopwatch.StartNew();
                        bool printed = await d.PrintAsync();
                        Check(printed, $"dialog printed ({sw2.ElapsedMilliseconds} ms), message '{d.ResultMessage}'");
                        var outDoc = await PrintTests.WaitForOutput(file);
                        Check(outDoc != null, "dialog output file readable");
                        if (outDoc != null)
                        {
                            Check(parts.Length < 2 || outDoc.PageCount.ToString(CultureInfo.InvariantCulture) == parts[1],
                                $"dialog output has {outDoc.PageCount} pages (expected {(parts.Length > 1 ? parts[1] : "?")})");
                            await PdfiumThread.InvokeAsync(() => { outDoc.Dispose(); return 0; });
                        }
                        Check(!d.IsVisible, "dialog closed after printing");
                        dlg = null;
                        break;
                    }
                case "dlgclose":
                    dlg?.Close();
                    dlg = null;
                    break;
                case "dlgprinter": // switches the printer (only queried: printing is guarded separately)
                    await dlg!.SelectPrinterAsync(arg);
                    await Task.Delay(200);
                    break;
                case "dlgprintcancel": // dlgprintcancel:file.pdf|close  – cancel (or close the dialog) while the job runs
                    {
                        var parts = arg.Split('|');
                        var d = dlg!;
                        if ((d.PrinterBox.SelectedItem as ComboBoxItem)?.Tag as string != PrintTests.PdfPrinter)
                        {
                            Fail("refusing to print: selected printer is not " + PrintTests.PdfPrinter);
                            break;
                        }
                        d.OutputFileOverride = Path.GetFullPath(parts[0]);
                        var job = d.PrintAsync();
                        for (int i = 0; i < 200 && d.Progress.Value < 2; i++) await Task.Delay(20);
                        Check(d.Progress.Value >= 2 && !job.IsCompleted, $"job running (progress {d.Progress.Value}/{d.Progress.Maximum})");
                        bool close = parts.Length > 1 && parts[1] == "close";
                        if (close) d.Close(); else Click(d.CancelButton);
                        bool printed = await job;
                        Check(!printed && d.ResultMessage == "Drucken abgebrochen", $"job cancelled, message '{d.ResultMessage}'");
                        if (close)
                        {
                            Check(!d.IsVisible, "dialog closed after the job was aborted");
                            dlg = null;
                        }
                        else
                        {
                            Check(d.IsVisible && d.CanPrint && d.OptionsPanel.IsEnabled, "dialog stays open and usable after cancelling");
                        }
                        break;
                    }
                case "dlgprops": // opens the driver's own settings dialog; a helper thread confirms it with OK
                    {
                        var d = dlg!;
                        var known = DialogCloser.TopLevelWindows();
                        string? seen = null;
                        var closer = new System.Threading.Thread(() => seen = DialogCloser.CloseNewDialog(known, 15000)) { IsBackground = true };
                        closer.Start();
                        var sw3 = Stopwatch.StartNew();
                        Click(d.PropertiesButton); // modal until the helper closes it
                        closer.Join();
                        Check(seen != null, $"driver settings dialog appeared and was confirmed: {seen} ({sw3.ElapsedMilliseconds} ms)");
                        await Task.Delay(500);
                        Check(d.CanPrint, "dialog still ready to print after driver settings");
                        break;
                    }
                case "mainprint": // mainprint:file.pdf|pages  – the real path: main window -> modal dialog -> status message
                    {
                        var parts = arg.Split('|');
                        string file = Path.GetFullPath(parts[0]);
                        if (File.Exists(file)) File.Delete(file);
                        var method = typeof(MainWindow).GetMethod("ShowPrintDialogAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
                        var task = (Task)method.Invoke(w, null)!;
                        PrintWindow? pw = null;
                        for (int i = 0; i < 100 && pw == null; i++)
                        {
                            await Task.Delay(100);
                            pw = Application.Current.Windows.OfType<PrintWindow>().FirstOrDefault(x => x.IsVisible);
                        }
                        Check(pw != null, "print dialog opened modally from the main window");
                        if (pw == null) break;
                        await pw.PrinterReady;
                        await pw.SelectPrinterAsync(PrintTests.PdfPrinter);
                        if ((pw.PrinterBox.SelectedItem as ComboBoxItem)?.Tag as string != PrintTests.PdfPrinter)
                        {
                            Fail("refusing to print: selected printer is not " + PrintTests.PdfPrinter);
                            pw.Close();
                            await task;
                            break;
                        }
                        pw.OutputFileOverride = file;
                        bool ok = await pw.PrintAsync();
                        await task;
                        Check(ok && !pw.IsVisible, "printed and dialog closed");
                        var outDoc = await PrintTests.WaitForOutput(file);
                        Check(outDoc != null && (parts.Length < 2 || outDoc.PageCount.ToString(CultureInfo.InvariantCulture) == parts[1]),
                            $"main window print output has {outDoc?.PageCount} pages (expected {(parts.Length > 1 ? parts[1] : "?")})");
                        if (outDoc != null) await PdfiumThread.InvokeAsync(() => { outDoc.Dispose(); return 0; });
                        break;
                    }
                default:
                    Fail("unknown step " + step);
                    break;
            }
        }
        dlg?.Close();
        w.Close();
    }

    private static void Click(System.Windows.Controls.Primitives.ButtonBase b) =>
        b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    private static int CountImages(DependencyObject parent)
    {
        int n = 0;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var c = VisualTreeHelper.GetChild(parent, i);
            if (c is Image { Source: not null }) n++;
            n += CountImages(c);
        }
        return n;
    }

    internal static void Snap(Window w, string path)
    {
        var root = (FrameworkElement)w.Content;
        var dpi = VisualTreeHelper.GetDpi(w);
        int pw = (int)Math.Ceiling(root.ActualWidth * dpi.DpiScaleX);
        int ph = (int)Math.Ceiling(root.ActualHeight * dpi.DpiScaleY);
        var rtb = new RenderTargetBitmap(pw, ph, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        rtb.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
        Console.WriteLine($"  snapshot {path} ({pw}x{ph}, dpi scale {dpi.DpiScaleX})");
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var c = VisualTreeHelper.GetChild(parent, i);
            if (c is T t) return t;
            var r = FindChild<T>(c);
            if (r != null) return r;
        }
        return null;
    }

    // ------------------------------------------------------------------ engine + registry tests

    private static async Task RunUnitTests()
    {
        string dir = Environment.GetEnvironmentVariable("HARNESS_DATA") ?? "testdata";
        Application.Current.MainWindow?.Hide();

        async Task<Exception?> TryLoad(string file, string? pw)
        {
            var data = File.ReadAllBytes(Path.Combine(dir, file));
            try
            {
                var doc = await PdfiumThread.InvokeAsync(() => PdfiumDocument.Load(data, pw));
                await PdfiumThread.InvokeAsync(() => { doc.Dispose(); return 0; });
                return null;
            }
            catch (Exception ex) { return ex; }
        }

        Console.WriteLine("engine:");
        Check(await TryLoad("mehrseitig.pdf", null) == null, "loads normal PDF");
        Check(await TryLoad("passwort.pdf", null) is PdfPasswordRequiredException { PasswordWasGiven: false }, "password required detected");
        Check(await TryLoad("passwort.pdf", "falsch") is PdfPasswordRequiredException { PasswordWasGiven: true }, "wrong password detected");
        Check(await TryLoad("passwort.pdf", "geheim") == null, "correct password opens");
        Check(await TryLoad("kaputt.pdf", null) is PdfLoadException, "broken file -> PdfLoadException");
        Check(await TryLoad("leer.pdf", null) is PdfLoadException, "empty file -> PdfLoadException");

        // Render checks: page sizes, rotation, region rendering, form fields.
        var bytes = File.ReadAllBytes(Path.Combine(dir, "mehrseitig.pdf"));
        var d = await PdfiumThread.InvokeAsync(() => PdfiumDocument.Load(bytes, null));
        Check(d.PageCount == 40, "page count 40");
        var s3 = d.GetPageSize(2);
        Check(Math.Abs(s3.Width - 842) < 1 && Math.Abs(s3.Height - 595) < 1, $"page 3 (/Rotate 90) reports rotated size {s3.Width}x{s3.Height}");
        var full = await PdfiumThread.InvokeAsync(() => d.Render(0, 595, 842, new Int32Rect(0, 0, 595, 842), 0));
        Check(full is { PixelWidth: 595, PixelHeight: 842, IsFrozen: true }, "full render size + frozen");
        var region = await PdfiumThread.InvokeAsync(() => d.Render(0, 2380, 3368, new Int32Rect(100, 200, 300, 150), 0));
        Check(region is { PixelWidth: 300, PixelHeight: 150 }, "region render size");
        var rot = await PdfiumThread.InvokeAsync(() => d.Render(0, 842, 595, new Int32Rect(0, 0, 842, 595), 1));
        Check(rot is { PixelWidth: 842, PixelHeight: 595 }, "rotated render size");
        var outOfRange = await PdfiumThread.InvokeAsync(() => d.Render(99, 10, 10, new Int32Rect(0, 0, 10, 10), 0));
        Check(outOfRange == null, "out-of-range page -> null");
        // red frame at (20,20) of page 1 must be visible in the full render
        Check(full != null && Enumerable.Range(16, 9).Any(x => IsReddish(full, x, 300)), "frame pixel is red (content actually rendered)");
        if (full != null) Save(full, Path.Combine(Environment.GetEnvironmentVariable("HARNESS_OUT") ?? ".", "page1.png"));
        Check(full != null && IsWhite(full, 5, 5), "background is white");
        await PdfiumThread.InvokeAsync(() => { d.Dispose(); return 0; });
        Check(d.IsDisposed, "disposed");
        var afterDispose = await PdfiumThread.InvokeAsync(() => d.Render(0, 10, 10, new Int32Rect(0, 0, 10, 10), 0));
        Check(afterDispose == null, "render after dispose -> null (no crash)");

        var formBytes = File.ReadAllBytes(Path.Combine(dir, "formular.pdf"));
        var f = await PdfiumThread.InvokeAsync(() => PdfiumDocument.Load(formBytes, null));
        var fbmp = await PdfiumThread.InvokeAsync(() => f.Render(0, 1190, 1684, new Int32Rect(0, 0, 1190, 1684), 0));
        Check(fbmp != null && CountDark(fbmp, new Int32Rect(120, 240, 600, 50)) > 50, "form field value is drawn");
        if (fbmp != null) Save(fbmp, Path.Combine(Environment.GetEnvironmentVariable("HARNESS_OUT") ?? ".", "form.png"));
        await PdfiumThread.InvokeAsync(() => { f.Dispose(); return 0; });

        // Thread-affinity guard
        Check(Throws(() => PdfiumDocument.Load(bytes, null)), "Load off the PDFium thread throws");

        await PrintTests.Run(dir, Check);

        Console.WriteLine("registry:");
        if (Environment.GetEnvironmentVariable("HARNESS_REGISTRY") == "1")
        {
            FileAssociation.Register();
            Check(FileAssociation.IsRegisteredForThisExe(), "registered for this exe");
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\.pdf\OpenWithProgids"))
                Check(k?.GetValueNames().Contains(FileAssociation.ProgId) == true, ".pdf OpenWithProgids contains ProgID");
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications"))
                Check(k?.GetValue(FileAssociation.AppName) as string == @"Software\PdfSicht\Capabilities", "RegisteredApplications entry");
            FileAssociation.Unregister();
            Check(!FileAssociation.IsRegisteredForThisExe(), "unregistered");
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\.pdf\OpenWithProgids"))
                Check(k?.GetValueNames().Contains(FileAssociation.ProgId) != true, "OpenWithProgids value removed");
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\" + FileAssociation.ProgId))
                Check(k == null, "ProgID removed");
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\PdfSicht"))
                Check(k == null, "app key removed");
        }
        else Console.WriteLine("  (skipped, set HARNESS_REGISTRY=1)");
    }

    private static bool Throws(Action a)
    {
        try { a(); return false; } catch (InvalidOperationException) { return true; }
    }

    internal static byte[] Pixels(BitmapSource b, Int32Rect r)
    {
        var px = new byte[r.Width * r.Height * 4];
        b.CopyPixels(r, px, r.Width * 4, 0);
        return px;
    }

    internal static bool IsReddish(BitmapSource b, int x, int y)
    {
        var p = Pixels(b, new Int32Rect(x, y, 1, 1)); // BGRx
        return p[2] > 150 && p[1] < 100 && p[0] < 100;
    }

    internal static bool IsWhite(BitmapSource b, int x, int y)
    {
        var p = Pixels(b, new Int32Rect(x, y, 1, 1));
        return p[0] > 250 && p[1] > 250 && p[2] > 250;
    }

    internal static int CountDark(BitmapSource b, Int32Rect r)
    {
        var p = Pixels(b, r);
        int n = 0;
        for (int i = 0; i < p.Length; i += 4) if (p[i] + p[i + 1] + p[i + 2] < 200) n++;
        return n;
    }

    internal static void Save(BitmapSource b, string path)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(b));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
