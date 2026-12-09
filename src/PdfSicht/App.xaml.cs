using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;

namespace PdfSicht;

public partial class App : Application
{
    private const string Usage =
        "PdfSicht – leichtgewichtiger PDF-Viewer\n\n" +
        "Aufruf:\n" +
        "  PdfSicht.exe [Datei.pdf ...]\n" +
        "  PdfSicht.exe --register      .pdf-Dateien mit PdfSicht verknüpfen (aktueller Benutzer)\n" +
        "  PdfSicht.exe --unregister    Verknüpfung wieder entfernen\n" +
        "  PdfSicht.exe --render Datei.pdf Bild.png [Seite] [Breite]\n" +
        "                               eine Seite als PNG exportieren (Standard: Seite 1, 1200 px)\n\n" +
        "Optionen:\n" +
        "  --quiet    bei --register/--unregister keine Meldung anzeigen\n\n" +
        "Jede PDF-Datei wird in einem eigenen Fenster geöffnet.";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        var args = e.Args;
        bool quiet = args.Any(a => IsSwitch(a, "quiet"));

        if (args.Any(a => IsSwitch(a, "help") || a is "-h" or "/?" or "-?"))
        {
            MessageBox.Show(Usage, "PdfSicht", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }
        int renderIndex = Array.FindIndex(args, a => IsSwitch(a, "render"));
        if (renderIndex >= 0)
        {
            Shutdown(RenderToPng(args.Skip(renderIndex + 1).ToArray()));
            return;
        }
        if (args.Any(a => IsSwitch(a, "register")))
        {
            Shutdown(RunRegistration(register: true, quiet) ? 0 : 1);
            return;
        }
        if (args.Any(a => IsSwitch(a, "unregister")))
        {
            Shutdown(RunRegistration(register: false, quiet) ? 0 : 1);
            return;
        }

        string[] knownSwitches = { "quiet", "help", "register", "unregister", "render" };
        var files = args
            .Where(a => !a.StartsWith("--", StringComparison.Ordinal) && !knownSwitches.Any(s => IsSwitch(a, s)))
            .ToList();

        // One window per file: further files are handed to new processes.
        foreach (var extra in files.Skip(1))
            StartNewInstance(extra);

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
        if (files.Count > 0)
            _ = window.OpenFileAsync(files[0]);
    }

    /// <summary>
    /// --render in.pdf out.png [page] [width]. Exit codes: 0 ok, 1 usage, 2 cannot read/open,
    /// 3 password protected, 4 render/write failed.
    /// </summary>
    private static int RenderToPng(string[] a)
    {
        if (a.Length < 2) return 1;
        int page = a.Length > 2 && int.TryParse(a[2], out int p) ? p : 1;
        int width = a.Length > 3 && int.TryParse(a[3], out int w) ? w : 1200;
        if (page < 1 || width < 1 || width > 20000) return 1;

        Pdfium.PdfiumDocument doc;
        try
        {
            var data = File.ReadAllBytes(a[0]);
            doc = Pdfium.PdfiumThread.InvokeAsync(() => Pdfium.PdfiumDocument.Load(data, null)).GetAwaiter().GetResult();
        }
        catch (Pdfium.PdfPasswordRequiredException) { return 3; }
        catch { return 2; }

        try
        {
            var bmp = Pdfium.PdfiumThread.InvokeAsync(() =>
            {
                if (page > doc.PageCount) return null;
                var size = doc.GetPageSize(page - 1);
                int height = (int)Math.Max(1, Math.Round(width * size.Height / size.Width));
                return doc.Render(page - 1, width, height, new Int32Rect(0, 0, width, height), 0);
            }).GetAwaiter().GetResult();
            if (bmp == null) return 4;

            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var fs = File.Create(a[1]);
            encoder.Save(fs);
            return 0;
        }
        catch { return 4; }
        finally
        {
            Pdfium.PdfiumThread.InvokeAsync(() => { doc.Dispose(); return 0; }).GetAwaiter().GetResult();
        }
    }

    private static bool IsSwitch(string arg, string name) =>
        arg.Equals("--" + name, StringComparison.OrdinalIgnoreCase) ||
        arg.Equals("/" + name, StringComparison.OrdinalIgnoreCase);

    public static void StartNewInstance(string? file)
    {
        try
        {
            var psi = new ProcessStartInfo(FileAssociation.ExePath) { UseShellExecute = false };
            if (file != null) psi.ArgumentList.Add(Path.GetFullPath(file));
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Neues Fenster konnte nicht gestartet werden:\n" + ex.Message, "PdfSicht",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Registers/unregisters the .pdf association. Returns true on success.</summary>
    public static bool RunRegistration(bool register, bool quiet, Window? owner = null)
    {
        try
        {
            if (register)
            {
                FileAssociation.Register();
                if (!quiet)
                {
                    var answer = ShowMessage(owner,
                        "PdfSicht ist jetzt für .pdf-Dateien registriert (nur für Ihr Benutzerkonto).\n\n" +
                        "Windows erlaubt Programmen nicht, sich selbst als Standard festzulegen. " +
                        "Bitte wählen Sie PdfSicht in den Windows-Einstellungen unter „Standard-Apps“ für .pdf aus " +
                        "(oder per Rechtsklick auf eine PDF-Datei › „Öffnen mit“ › „Andere App auswählen“ › „Immer“).\n\n" +
                        "Einstellungen jetzt öffnen?",
                        MessageBoxButton.YesNo, MessageBoxImage.Information);
                    if (answer == MessageBoxResult.Yes) FileAssociation.OpenDefaultAppsSettings();
                }
            }
            else
            {
                FileAssociation.Unregister();
                if (!quiet)
                    ShowMessage(owner, "Die Verknüpfung von PdfSicht mit .pdf-Dateien wurde entfernt.",
                        MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return true;
        }
        catch (Exception ex)
        {
            if (!quiet)
                ShowMessage(owner, "Die Registrierung konnte nicht geändert werden:\n" + ex.Message,
                    MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private static MessageBoxResult ShowMessage(Window? owner, string text, MessageBoxButton buttons, MessageBoxImage icon) =>
        owner != null
            ? MessageBox.Show(owner, text, "PdfSicht", buttons, icon)
            : MessageBox.Show(text, "PdfSicht", buttons, icon);

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Debug.WriteLine(e.Exception);
        MessageBox.Show("Unerwarteter Fehler:\n" + e.Exception.Message, "PdfSicht", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
