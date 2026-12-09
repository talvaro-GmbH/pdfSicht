using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PdfSicht;

/// <summary>
/// Registers PdfSicht as a handler for .pdf files for the current user (HKCU, no admin rights).
/// Since Windows 8 an application can no longer silently make itself the default; after
/// registering, the user confirms the choice in the Windows settings (opened automatically)
/// or in the "Open with" dialog.
/// </summary>
internal static class FileAssociation
{
    public const string AppName = "PdfSicht";
    public const string ProgId = "PdfSicht.Document";
    private const string Extension = ".pdf";
    private const string AppKeyPath = @"Software\PdfSicht";
    private const string CapabilitiesPath = AppKeyPath + @"\Capabilities";
    private const string ClassesPath = @"Software\Classes";

    public static string ExePath =>
        Environment.ProcessPath ?? throw new InvalidOperationException("Programmpfad unbekannt.");

    private static string ExeFileName => Path.GetFileName(ExePath);
    private static string OpenCommand => $"\"{ExePath}\" \"%1\"";
    private static string IconRef => $"\"{ExePath}\",0";

    /// <summary>True if the registration exists and points to this executable.</summary>
    public static bool IsRegisteredForThisExe()
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{ClassesPath}\{ProgId}\shell\open\command");
        return string.Equals(key?.GetValue(null) as string, OpenCommand, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True if any PdfSicht registration exists (possibly for another copy of the EXE).</summary>
    public static bool IsRegistered()
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{ClassesPath}\{ProgId}");
        return key != null;
    }

    public static void Register()
    {
        using (var prog = Registry.CurrentUser.CreateSubKey($@"{ClassesPath}\{ProgId}"))
        {
            prog.SetValue(null, "PDF-Dokument");
            prog.SetValue("FriendlyTypeName", "PDF-Dokument");
            using (var icon = prog.CreateSubKey("DefaultIcon")) icon.SetValue(null, IconRef);
            using (var cmd = prog.CreateSubKey(@"shell\open\command")) cmd.SetValue(null, OpenCommand);
            using (var app = prog.CreateSubKey("Application"))
            {
                app.SetValue("ApplicationName", AppName);
                app.SetValue("ApplicationIcon", IconRef);
            }
        }

        // Offer PdfSicht in "Open with" for .pdf.
        using (var owp = Registry.CurrentUser.CreateSubKey($@"{ClassesPath}\{Extension}\OpenWithProgids"))
            owp.SetValue(ProgId, Array.Empty<byte>(), RegistryValueKind.None);

        using (var app = Registry.CurrentUser.CreateSubKey($@"{ClassesPath}\Applications\{ExeFileName}"))
        {
            app.SetValue("FriendlyAppName", AppName);
            using (var types = app.CreateSubKey("SupportedTypes")) types.SetValue(Extension, "");
            using (var icon = app.CreateSubKey("DefaultIcon")) icon.SetValue(null, IconRef);
            using (var cmd = app.CreateSubKey(@"shell\open\command")) cmd.SetValue(null, OpenCommand);
        }

        // Capabilities + RegisteredApplications make PdfSicht appear in Settings > Default apps.
        using (var caps = Registry.CurrentUser.CreateSubKey(CapabilitiesPath))
        {
            caps.SetValue("ApplicationName", AppName);
            caps.SetValue("ApplicationDescription", "Leichtgewichtiger PDF-Viewer");
            caps.SetValue("ApplicationIcon", IconRef);
            using var fa = caps.CreateSubKey("FileAssociations");
            fa.SetValue(Extension, ProgId);
        }
        using (var reg = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications"))
            reg.SetValue(AppName, CapabilitiesPath);

        NotifyShell();
    }

    public static void Unregister()
    {
        using (var classes = Registry.CurrentUser.OpenSubKey(ClassesPath, writable: true))
        {
            classes?.DeleteSubKeyTree(ProgId, throwOnMissingSubKey: false);
            classes?.DeleteSubKeyTree($@"Applications\{ExeFileName}", throwOnMissingSubKey: false);
            using (var owp = classes?.OpenSubKey($@"{Extension}\OpenWithProgids", writable: true))
                owp?.DeleteValue(ProgId, throwOnMissingValue: false);
            // Remove the keys only if nothing else lives in them.
            DeleteIfEmpty(classes, $@"{Extension}\OpenWithProgids");
            DeleteIfEmpty(classes, Extension);
        }
        Registry.CurrentUser.DeleteSubKeyTree(AppKeyPath, throwOnMissingSubKey: false);
        using (var reg = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications", writable: true))
            reg?.DeleteValue(AppName, throwOnMissingValue: false);

        NotifyShell();
    }

    private static void DeleteIfEmpty(RegistryKey? parent, string subKey)
    {
        if (parent == null) return;
        using (var key = parent.OpenSubKey(subKey))
        {
            if (key == null || key.SubKeyCount > 0 || key.ValueCount > 0) return;
        }
        parent.DeleteSubKey(subKey, throwOnMissingSubKey: false);
    }

    /// <summary>Opens Settings > Default apps, directly on PdfSicht where supported (Windows 11).</summary>
    public static void OpenDefaultAppsSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo($"ms-settings:defaultapps?registeredAppUser={Uri.EscapeDataString(AppName)}") { UseShellExecute = true });
        }
        catch
        {
            try { Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true }); }
            catch { /* settings app unavailable: the registration itself succeeded */ }
        }
    }

    private static void NotifyShell() => SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0x0000 /* SHCNF_IDLIST */, IntPtr.Zero, IntPtr.Zero);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
}
