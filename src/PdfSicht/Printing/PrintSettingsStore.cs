using System;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;

namespace PdfSicht.Printing;

/// <summary>Print options PdfSicht remembers between prints (HKCU\Software\PdfSicht\Print).</summary>
internal sealed record StoredPrintSettings
{
    public string? Printer { get; init; }
    /// <summary>Paper code (DMPAPER_*) for <see cref="Printer"/>, 0 = driver default.</summary>
    public short Paper { get; init; }
    public DuplexMode? Duplex { get; init; }
    public bool Grayscale { get; init; }
    public bool Collate { get; init; } = true;
    public PageScaling Scaling { get; init; } = PageScaling.ShrinkOversized;
    public double CustomScale { get; init; } = 1.0;
    public OrientationMode Orientation { get; init; } = OrientationMode.Auto;
    public int PagesPerSheet { get; init; } = 1;
    public bool PageBorder { get; init; }
    public bool AsImage { get; init; }
}

internal static class PrintSettingsStore
{
    private const string KeyPath = @"Software\PdfSicht\Print";

    /// <summary>The test harness switches this off so test runs neither use nor overwrite the user's settings.</summary>
    internal static bool Enabled = true;

    public static StoredPrintSettings Load()
    {
        var defaults = new StoredPrintSettings();
        if (!Enabled) return defaults;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            if (key == null) return defaults;
            int Int(string name, int fallback) => key.GetValue(name) is int i ? i : fallback;
            T EnumValue<T>(string name, T fallback) where T : struct, Enum =>
                Enum.IsDefined(typeof(T), Int(name, Convert.ToInt32(fallback))) ? (T)(object)Int(name, Convert.ToInt32(fallback)) : fallback;

            int duplex = Int("Duplex", -1);
            double scale = double.TryParse(key.GetValue("CustomScale") as string, NumberStyles.Float, CultureInfo.InvariantCulture, out double s)
                && s >= 0.01 && s <= 10 ? s : 1.0;
            int perSheet = Int("PagesPerSheet", 1);
            return new StoredPrintSettings
            {
                Printer = key.GetValue("Printer") as string,
                Paper = (short)Int("Paper", 0),
                Duplex = Enum.IsDefined(typeof(DuplexMode), duplex) ? (DuplexMode)duplex : null,
                Grayscale = Int("Grayscale", 0) != 0,
                Collate = Int("Collate", 1) != 0,
                Scaling = EnumValue("Scaling", defaults.Scaling),
                CustomScale = scale,
                Orientation = EnumValue("Orientation", defaults.Orientation),
                PagesPerSheet = Array.IndexOf(PrintLayout.PagesPerSheetChoices, perSheet) >= 0 ? perSheet : 1,
                PageBorder = Int("PageBorder", 0) != 0,
                AsImage = Int("AsImage", 0) != 0,
            };
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Loading print settings failed: " + ex.Message);
            return defaults;
        }
    }

    public static void Save(StoredPrintSettings s)
    {
        if (!Enabled) return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
            key.SetValue("Printer", s.Printer ?? "");
            key.SetValue("Paper", (int)s.Paper, RegistryValueKind.DWord);
            key.SetValue("Duplex", s.Duplex is { } d ? (int)d : -1, RegistryValueKind.DWord);
            key.SetValue("Grayscale", s.Grayscale ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("Collate", s.Collate ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("Scaling", (int)s.Scaling, RegistryValueKind.DWord);
            key.SetValue("CustomScale", s.CustomScale.ToString("R", CultureInfo.InvariantCulture));
            key.SetValue("Orientation", (int)s.Orientation, RegistryValueKind.DWord);
            key.SetValue("PagesPerSheet", s.PagesPerSheet, RegistryValueKind.DWord);
            key.SetValue("PageBorder", s.PageBorder ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("AsImage", s.AsImage ? 1 : 0, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Saving print settings failed: " + ex.Message);
        }
    }
}
