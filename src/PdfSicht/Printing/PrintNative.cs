using System;
using System.Runtime.InteropServices;

namespace PdfSicht.Printing;

/// <summary>Minimal Win32 surface for printing: printer enumeration/settings (winspool) and GDI output.</summary>
internal static unsafe partial class PrintNative
{
    private const string Spool = "winspool.drv";
    private const string Gdi = "gdi32.dll";

    // EnumPrinters
    public const uint PRINTER_ENUM_LOCAL = 0x2;
    public const uint PRINTER_ENUM_CONNECTIONS = 0x4;

    // DocumentProperties
    public const int DM_OUT_BUFFER = 2;
    public const int DM_IN_PROMPT = 4;
    public const int DM_IN_BUFFER = 8;
    public const int IDOK = 1;

    // DeviceCapabilities
    public const ushort DC_PAPERS = 2;
    public const ushort DC_PAPERSIZE = 3;
    public const ushort DC_DUPLEX = 7;
    public const ushort DC_PAPERNAMES = 16;
    public const ushort DC_COPIES = 18;
    public const ushort DC_COLLATE = 22;
    public const ushort DC_COLORDEVICE = 32;

    // GetDeviceCaps
    public const int HORZRES = 8;
    public const int VERTRES = 10;
    public const int LOGPIXELSX = 88;
    public const int LOGPIXELSY = 90;
    public const int PHYSICALWIDTH = 110;
    public const int PHYSICALHEIGHT = 111;
    public const int PHYSICALOFFSETX = 112;
    public const int PHYSICALOFFSETY = 113;

    // GDI
    public const int HALFTONE = 4;
    public const uint SRCCOPY = 0x00CC0020;
    public const uint DIB_RGB_COLORS = 0;
    public const int NULL_BRUSH = 5;
    public const int PS_SOLID = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct DOCINFOW
    {
        public int cbSize;
        public IntPtr lpszDocName;
        public IntPtr lpszOutput;
        public IntPtr lpszDatatype;
        public uint fwType;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    // ---- winspool ----

    [LibraryImport(Spool, EntryPoint = "EnumPrintersW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EnumPrinters(uint flags, string? name, uint level, IntPtr buffer, uint bufferSize, out uint needed, out uint returned);

    [LibraryImport(Spool, EntryPoint = "GetDefaultPrinterW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetDefaultPrinter(char* buffer, ref int size);

    [LibraryImport(Spool, EntryPoint = "OpenPrinterW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool OpenPrinter(string name, out IntPtr printer, IntPtr defaults);

    [LibraryImport(Spool, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ClosePrinter(IntPtr printer);

    [LibraryImport(Spool, EntryPoint = "GetPrinterW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetPrinter(IntPtr printer, uint level, IntPtr buffer, uint bufferSize, out uint needed);

    [LibraryImport(Spool, EntryPoint = "DocumentPropertiesW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial int DocumentProperties(IntPtr hwnd, IntPtr printer, string deviceName, IntPtr devModeOut, IntPtr devModeIn, int mode);

    [LibraryImport(Spool, EntryPoint = "DeviceCapabilitiesW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial int DeviceCapabilities(string device, string? port, ushort capability, IntPtr output, IntPtr devMode);

    // ---- gdi32 ----

    [LibraryImport(Gdi, EntryPoint = "CreateDCW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial IntPtr CreateDC(string? driver, string device, string? output, IntPtr devMode);

    [LibraryImport(Gdi, EntryPoint = "CreateICW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial IntPtr CreateIC(string? driver, string device, string? output, IntPtr devMode);

    [LibraryImport(Gdi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteDC(IntPtr dc);

    [LibraryImport(Gdi)]
    public static partial int GetDeviceCaps(IntPtr dc, int index);

    [LibraryImport(Gdi, EntryPoint = "StartDocW", SetLastError = true)]
    public static partial int StartDoc(IntPtr dc, ref DOCINFOW info);

    [LibraryImport(Gdi, SetLastError = true)]
    public static partial int EndDoc(IntPtr dc);

    [LibraryImport(Gdi)]
    public static partial int AbortDoc(IntPtr dc);

    [LibraryImport(Gdi, SetLastError = true)]
    public static partial int StartPage(IntPtr dc);

    [LibraryImport(Gdi, SetLastError = true)]
    public static partial int EndPage(IntPtr dc);

    [LibraryImport(Gdi)]
    public static partial int SaveDC(IntPtr dc);

    [LibraryImport(Gdi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool RestoreDC(IntPtr dc, int savedDc);

    [LibraryImport(Gdi)]
    public static partial int IntersectClipRect(IntPtr dc, int left, int top, int right, int bottom);

    [LibraryImport(Gdi)]
    public static partial int SetStretchBltMode(IntPtr dc, int mode);

    [LibraryImport(Gdi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr previous);

    [LibraryImport(Gdi)]
    public static partial int StretchDIBits(IntPtr dc, int xDest, int yDest, int destWidth, int destHeight,
        int xSrc, int ySrc, int srcWidth, int srcHeight, IntPtr bits, BITMAPINFOHEADER* info, uint usage, uint rop);

    [LibraryImport(Gdi)]
    public static partial IntPtr GetStockObject(int index);

    [LibraryImport(Gdi)]
    public static partial IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [LibraryImport(Gdi)]
    public static partial IntPtr CreatePen(int style, int width, uint color);

    [LibraryImport(Gdi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteObject(IntPtr obj);

    [LibraryImport(Gdi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool Rectangle(IntPtr dc, int left, int top, int right, int bottom);
}
