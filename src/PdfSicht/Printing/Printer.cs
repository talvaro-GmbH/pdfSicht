using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;

namespace PdfSicht.Printing;

public enum DuplexMode
{
    None,
    LongEdge,
    ShortEdge,
}

/// <summary>
/// A copy of a printer driver's DEVMODEW (including the driver-private part).
/// Only the public fields PdfSicht changes are exposed.
/// </summary>
internal sealed class DevMode
{
    // DEVMODEW field offsets (the printer part of the union)
    private const int OffFields = 72, OffOrientation = 76, OffPaperSize = 78, OffCopies = 86,
        OffColor = 92, OffDuplex = 94, OffCollate = 100;

    private const uint DM_ORIENTATION = 0x1, DM_PAPERSIZE = 0x2, DM_PAPERLENGTH = 0x4, DM_PAPERWIDTH = 0x8,
        DM_COPIES = 0x100, DM_COLOR = 0x800, DM_DUPLEX = 0x1000, DM_COLLATE = 0x8000, DM_FORMNAME = 0x10000;

    private readonly byte[] _bytes;

    public DevMode(byte[] bytes)
    {
        if (bytes.Length < 104) throw new ArgumentException("DEVMODE too small", nameof(bytes));
        _bytes = bytes;
    }

    public byte[] Bytes => _bytes;
    public DevMode Clone() => new((byte[])_bytes.Clone());

    private uint Fields
    {
        get => BitConverter.ToUInt32(_bytes, OffFields);
        set => BitConverter.TryWriteBytes(_bytes.AsSpan(OffFields), value);
    }

    private short Get(int offset) => BitConverter.ToInt16(_bytes, offset);
    private void Set(int offset, short value, uint field)
    {
        BitConverter.TryWriteBytes(_bytes.AsSpan(offset), value);
        Fields |= field;
    }

    public bool HasOrientation => (Fields & DM_ORIENTATION) != 0;
    public bool Landscape
    {
        get => HasOrientation && Get(OffOrientation) == 2;
        set => Set(OffOrientation, (short)(value ? 2 : 1), DM_ORIENTATION);
    }

    public short PaperSize
    {
        get => (Fields & DM_PAPERSIZE) != 0 ? Get(OffPaperSize) : (short)0;
        set
        {
            Set(OffPaperSize, value, DM_PAPERSIZE);
            Fields &= ~(DM_PAPERLENGTH | DM_PAPERWIDTH | DM_FORMNAME); // the paper code wins
        }
    }

    public short Copies
    {
        get => (Fields & DM_COPIES) != 0 ? Get(OffCopies) : (short)1;
        set => Set(OffCopies, value, DM_COPIES);
    }

    public bool Collate
    {
        get => (Fields & DM_COLLATE) != 0 && Get(OffCollate) == 1;
        set => Set(OffCollate, (short)(value ? 1 : 0), DM_COLLATE);
    }

    /// <summary>null if the driver does not report a colour setting.</summary>
    public bool? Color
    {
        get => (Fields & DM_COLOR) != 0 ? Get(OffColor) == 2 : null;
        set => Set(OffColor, (short)(value == false ? 1 : 2), DM_COLOR);
    }

    public DuplexMode Duplex
    {
        get => (Fields & DM_DUPLEX) == 0 ? DuplexMode.None : Get(OffDuplex) switch
        {
            2 => DuplexMode.LongEdge,  // DMDUP_VERTICAL
            3 => DuplexMode.ShortEdge, // DMDUP_HORIZONTAL
            _ => DuplexMode.None,
        };
        set => Set(OffDuplex, value switch { DuplexMode.LongEdge => 2, DuplexMode.ShortEdge => 3, _ => 1 }, DM_DUPLEX);
    }
}

internal sealed record PaperOption(short Id, string Name, Size SizeMm);

/// <summary>Paper and printable area of a printer for one DEVMODE, in device pixels.</summary>
internal readonly record struct PaperGeometry(int DpiX, int DpiY, int PhysicalWidth, int PhysicalHeight,
    int OffsetX, int OffsetY, int PrintableWidth, int PrintableHeight)
{
    /// <summary>Paper size in points (1/72").</summary>
    public double Width => PhysicalWidth * 72.0 / DpiX;
    public double Height => PhysicalHeight * 72.0 / DpiY;
    /// <summary>Printable area on the paper, in points.</summary>
    public Rect Printable => new(OffsetX * 72.0 / DpiX, OffsetY * 72.0 / DpiY, PrintableWidth * 72.0 / DpiX, PrintableHeight * 72.0 / DpiY);
    public bool IsLandscape => PhysicalWidth > PhysicalHeight;

    /// <summary>A borderless paper of the given size (in points), used when the printer cannot be queried.</summary>
    public static PaperGeometry FromPoints(double width, double height, double margin = 0)
    {
        const int dpi = 600;
        int w = (int)Math.Round(width / 72 * dpi), h = (int)Math.Round(height / 72 * dpi), m = (int)Math.Round(margin / 72 * dpi);
        return new PaperGeometry(dpi, dpi, w, h, m, m, w - 2 * m, h - 2 * m);
    }
}

/// <summary>Capabilities and default settings of one printer.</summary>
internal sealed class PrinterInfo
{
    public required string Name { get; init; }
    public required string PortName { get; init; }
    public required string DriverName { get; init; }
    public required DevMode DefaultDevMode { get; init; }
    public required IReadOnlyList<PaperOption> Papers { get; init; }
    public bool SupportsDuplex { get; init; }
    public bool SupportsColor { get; init; }
    public bool SupportsCollate { get; init; }
    public int MaxCopies { get; init; }

    /// <summary>The printer writes a file (e.g. "Microsoft Print to PDF") and normally asks for its name.</summary>
    public bool PrintsToFile
    {
        get
        {
            foreach (var port in PortName.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                if (port.Equals("PORTPROMPT:", StringComparison.OrdinalIgnoreCase) || port.Equals("FILE:", StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
    }

    /// <summary>File type written by a print-to-file printer, or null if unknown.</summary>
    public (string Extension, string Filter)? OutputFileType =>
        DriverName.Contains("PDF", StringComparison.OrdinalIgnoreCase) ? (".pdf", "PDF-Dateien (*.pdf)|*.pdf")
        : DriverName.Contains("XPS", StringComparison.OrdinalIgnoreCase) ? (".oxps", "XPS-Dokumente (*.oxps;*.xps)|*.oxps;*.xps")
        : null;
}

internal static class Printers
{
    /// <summary>Names of the local printers and printer connections, sorted.</summary>
    public static List<string> GetPrinterNames()
    {
        var names = new List<string>();
        uint flags = PrintNative.PRINTER_ENUM_LOCAL | PrintNative.PRINTER_ENUM_CONNECTIONS;
        PrintNative.EnumPrinters(flags, null, 4, IntPtr.Zero, 0, out uint needed, out _);
        if (needed == 0) return names;
        IntPtr buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!PrintNative.EnumPrinters(flags, null, 4, buffer, needed, out _, out uint count)) return names;
            int size = 2 * IntPtr.Size + 8; // PRINTER_INFO_4: pPrinterName, pServerName, Attributes (+ padding)
            if (IntPtr.Size == 4) size = 12;
            for (int i = 0; i < count; i++)
            {
                var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, i * size));
                if (!string.IsNullOrEmpty(name) && !names.Contains(name)) names.Add(name);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        names.Sort(StringComparer.CurrentCultureIgnoreCase);
        return names;
    }

    public static unsafe string? GetDefaultPrinterName()
    {
        int size = 0;
        PrintNative.GetDefaultPrinter(null, ref size);
        if (size <= 0) return null;
        var buffer = new char[size];
        fixed (char* p = buffer)
        {
            if (!PrintNative.GetDefaultPrinter(p, ref size)) return null;
        }
        return new string(buffer, 0, Math.Max(0, size - 1)).TrimEnd('\0');
    }

    /// <summary>Queries a printer's capabilities and default settings. Throws <see cref="Win32Exception"/> if unavailable.</summary>
    public static PrinterInfo Query(string name)
    {
        IntPtr printer = Open(name);
        string port = "", driver = "";
        DevMode devMode;
        try
        {
            (port, driver) = GetPortAndDriver(printer);
            int size = PrintNative.DocumentProperties(IntPtr.Zero, printer, name, IntPtr.Zero, IntPtr.Zero, 0);
            if (size <= 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            var bytes = new byte[size];
            unsafe
            {
                fixed (byte* p = bytes)
                {
                    if (PrintNative.DocumentProperties(IntPtr.Zero, printer, name, (IntPtr)p, IntPtr.Zero, PrintNative.DM_OUT_BUFFER) < 0)
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                }
            }
            devMode = new DevMode(bytes);
        }
        finally
        {
            PrintNative.ClosePrinter(printer);
        }

        return new PrinterInfo
        {
            Name = name,
            PortName = port,
            DriverName = driver,
            DefaultDevMode = devMode,
            Papers = GetPapers(name, port, devMode),
            SupportsDuplex = Capability(name, port, PrintNative.DC_DUPLEX, devMode) == 1,
            SupportsColor = Capability(name, port, PrintNative.DC_COLORDEVICE, devMode) == 1,
            SupportsCollate = Capability(name, port, PrintNative.DC_COLLATE, devMode) == 1,
            MaxCopies = Math.Max(1, Capability(name, port, PrintNative.DC_COPIES, devMode)),
        };
    }

    /// <summary>Lets the driver validate and complete changed settings.</summary>
    public static DevMode Merge(string name, DevMode devMode) => RunDocumentProperties(IntPtr.Zero, name, devMode, prompt: false) ?? devMode;

    /// <summary>Shows the driver's own settings dialog. Returns null if cancelled.</summary>
    public static DevMode? ShowProperties(IntPtr owner, string name, DevMode devMode) => RunDocumentProperties(owner, name, devMode, prompt: true);

    private static unsafe DevMode? RunDocumentProperties(IntPtr owner, string name, DevMode devMode, bool prompt)
    {
        IntPtr printer = Open(name);
        try
        {
            int size = PrintNative.DocumentProperties(owner, printer, name, IntPtr.Zero, IntPtr.Zero, 0);
            if (size <= 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            var output = new byte[Math.Max(size, devMode.Bytes.Length)];
            var input = devMode.Bytes;
            int mode = PrintNative.DM_IN_BUFFER | PrintNative.DM_OUT_BUFFER | (prompt ? PrintNative.DM_IN_PROMPT : 0);
            int result;
            fixed (byte* pOut = output)
            fixed (byte* pIn = input)
                result = PrintNative.DocumentProperties(owner, printer, name, (IntPtr)pOut, (IntPtr)pIn, mode);
            if (result < 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (prompt && result != PrintNative.IDOK) return null;
            return new DevMode(output);
        }
        finally
        {
            PrintNative.ClosePrinter(printer);
        }
    }

    /// <summary>Paper size and printable area for the given settings.</summary>
    public static unsafe PaperGeometry GetGeometry(string name, DevMode devMode)
    {
        IntPtr ic;
        fixed (byte* p = devMode.Bytes)
            ic = PrintNative.CreateIC(null, name, null, (IntPtr)p);
        if (ic == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            return ReadGeometry(ic);
        }
        finally
        {
            PrintNative.DeleteDC(ic);
        }
    }

    public static PaperGeometry ReadGeometry(IntPtr dc)
    {
        int Caps(int i) => PrintNative.GetDeviceCaps(dc, i);
        int dpiX = Caps(PrintNative.LOGPIXELSX), dpiY = Caps(PrintNative.LOGPIXELSY);
        int physW = Caps(PrintNative.PHYSICALWIDTH), physH = Caps(PrintNative.PHYSICALHEIGHT);
        int horz = Caps(PrintNative.HORZRES), vert = Caps(PrintNative.VERTRES);
        if (dpiX <= 0 || dpiY <= 0 || horz <= 0 || vert <= 0)
            throw new InvalidOperationException("Der Drucker liefert keine gültigen Papierdaten.");
        if (physW <= 0 || physH <= 0) { physW = horz; physH = vert; } // not a printer (e.g. display IC)
        return new PaperGeometry(dpiX, dpiY, physW, physH,
            Math.Max(0, Caps(PrintNative.PHYSICALOFFSETX)), Math.Max(0, Caps(PrintNative.PHYSICALOFFSETY)), horz, vert);
    }

    private static IntPtr Open(string name)
    {
        if (!PrintNative.OpenPrinter(name, out IntPtr printer, IntPtr.Zero) || printer == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return printer;
    }

    private static (string Port, string Driver) GetPortAndDriver(IntPtr printer)
    {
        PrintNative.GetPrinter(printer, 2, IntPtr.Zero, 0, out uint needed);
        if (needed == 0) return ("", "");
        IntPtr buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!PrintNative.GetPrinter(printer, 2, buffer, needed, out _)) return ("", "");
            // PRINTER_INFO_2: pServerName, pPrinterName, pShareName, pPortName, pDriverName, ...
            string port = Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, 3 * IntPtr.Size)) ?? "";
            string driver = Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, 4 * IntPtr.Size)) ?? "";
            return (port, driver);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static unsafe int Capability(string name, string port, ushort capability, DevMode devMode)
    {
        fixed (byte* p = devMode.Bytes)
            return PrintNative.DeviceCapabilities(name, port, capability, IntPtr.Zero, (IntPtr)p);
    }

    private static unsafe List<PaperOption> GetPapers(string name, string port, DevMode devMode)
    {
        var result = new List<PaperOption>();
        fixed (byte* dm = devMode.Bytes)
        {
            int count = PrintNative.DeviceCapabilities(name, port, PrintNative.DC_PAPERS, IntPtr.Zero, (IntPtr)dm);
            if (count <= 0 || count > 1000) return result;
            var ids = new short[count];
            var names = new char[count * 64];
            var sizes = new int[count * 2];
            fixed (short* pIds = ids)
            fixed (char* pNames = names)
            fixed (int* pSizes = sizes)
            {
                if (PrintNative.DeviceCapabilities(name, port, PrintNative.DC_PAPERS, (IntPtr)pIds, (IntPtr)dm) != count) return result;
                bool haveNames = PrintNative.DeviceCapabilities(name, port, PrintNative.DC_PAPERNAMES, (IntPtr)pNames, (IntPtr)dm) == count;
                bool haveSizes = PrintNative.DeviceCapabilities(name, port, PrintNative.DC_PAPERSIZE, (IntPtr)pSizes, (IntPtr)dm) == count;
                for (int i = 0; i < count; i++)
                {
                    string paperName = haveNames ? new string(names, i * 64, 64).TrimEnd('\0').Trim() : "";
                    if (paperName.Length == 0) paperName = "Papier " + ids[i];
                    var size = haveSizes ? new Size(sizes[2 * i] / 10.0, sizes[2 * i + 1] / 10.0) : Size.Empty;
                    result.Add(new PaperOption(ids[i], paperName, size));
                }
            }
        }
        return result;
    }
}
