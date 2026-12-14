using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PdfSicht.Pdfium;

/// <summary>
/// Minimal P/Invoke surface of PDFium (https://pdfium.googlesource.com/pdfium/).
/// PDFium is NOT thread-safe: every call must be made from <see cref="PdfiumThread"/>.
/// </summary>
internal static unsafe partial class PdfiumNative
{
    private const string Lib = "pdfium";

    // FPDF_GetLastError codes
    public const uint FPDF_ERR_SUCCESS = 0;
    public const uint FPDF_ERR_UNKNOWN = 1;
    public const uint FPDF_ERR_FILE = 2;
    public const uint FPDF_ERR_FORMAT = 3;
    public const uint FPDF_ERR_PASSWORD = 4;
    public const uint FPDF_ERR_SECURITY = 5;
    public const uint FPDF_ERR_PAGE = 6;

    // Render flags
    public const int FPDF_ANNOT = 0x01;
    public const int FPDF_GRAYSCALE = 0x08;
    public const int FPDF_PRINTING = 0x800;

    // FPDFPage_Flatten
    public const int FLAT_PRINT = 1;
    public const int FLATTEN_SUCCESS = 1;

    // Document permissions (PDF 32000-1, table 22)
    public const uint PDF_PERM_PRINT = 1 << 2;
    public const uint PDF_PERM_PRINT_HIGH_QUALITY = 1 << 11;

    // Bitmap formats
    public const int FPDFBitmap_BGRx = 3; // 0 unknown, 1 gray, 2 BGR, 3 BGRx, 4 BGRA

    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial void FPDF_InitLibrary();

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial IntPtr FPDF_LoadMemDocument64(void* dataBuf, nuint size, string? password);

    /// <summary>Returns <c>unsigned long</c>, which is 32 bit on Windows.</summary>
    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial uint FPDF_GetLastError();

    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial void FPDF_CloseDocument(IntPtr document);

    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial int FPDF_GetPageCount(IntPtr document);

    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial int FPDF_GetPageSizeByIndex(IntPtr document, int pageIndex, out double width, out double height);

    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial IntPtr FPDF_LoadPage(IntPtr document, int pageIndex);

    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial void FPDF_ClosePage(IntPtr page);

    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

    /// <summary>Renders a page onto a GDI device context (Windows only), e.g. a printer DC.</summary>
    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial void FPDF_RenderPage(IntPtr dc, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

    /// <summary>Merges annotation/form field appearances into the page content. Reload the page afterwards.</summary>
    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial int FPDFPage_Flatten(IntPtr page, int flag);

    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial uint FPDF_GetDocPermissions(IntPtr document);

    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial int FPDF_GetSecurityHandlerRevision(IntPtr document);

    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial IntPtr FPDFBitmap_CreateEx(int width, int height, int format, IntPtr firstScan, int stride);

    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial int FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);

    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial void FPDFBitmap_Destroy(IntPtr bitmap);

    // ---- Interactive forms (so that filled-in form fields are drawn) ----

    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial IntPtr FPDFDOC_InitFormFillEnvironment(IntPtr document, IntPtr formInfo);

    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial void FPDFDOC_ExitFormFillEnvironment(IntPtr formHandle);

    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial void FORM_OnAfterLoadPage(IntPtr page, IntPtr formHandle);

    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial void FORM_OnBeforeClosePage(IntPtr page, IntPtr formHandle);

    [LibraryImport(Lib)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvStdcall) })]
    public static partial void FPDF_FFLDraw(IntPtr formHandle, IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);
}
