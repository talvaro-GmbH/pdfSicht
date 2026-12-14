using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;

namespace PdfSicht.Printing;

public enum PageScaling
{
    /// <summary>Scale every page to the printable area (up or down).</summary>
    Fit,
    /// <summary>100 %, centred on the paper; whatever lies outside the printable area is cut off.</summary>
    ActualSize,
    /// <summary>Like <see cref="ActualSize"/>, but pages larger than the printable area are scaled down (Acrobat's default).</summary>
    ShrinkOversized,
    /// <summary>A fixed percentage.</summary>
    Custom,
}

public enum OrientationMode
{
    Auto,
    Portrait,
    Landscape,
}

public enum PageSubset
{
    All,
    Odd,
    Even,
}

/// <summary>Layout-relevant print options.</summary>
internal sealed record PrintLayoutOptions
{
    public PageScaling Scaling { get; init; } = PageScaling.ShrinkOversized;
    /// <summary>For <see cref="PageScaling.Custom"/>: 1.0 = 100 %.</summary>
    public double CustomScale { get; init; } = 1.0;
    public OrientationMode Orientation { get; init; } = OrientationMode.Auto;
    /// <summary>1, 2, 4, 6, 9 or 16.</summary>
    public int PagesPerSheet { get; init; } = 1;
}

/// <summary>One PDF page on a sheet: <see cref="Target"/> is in points on the paper (page after rotation).</summary>
internal readonly record struct PagePlacement(int PageIndex, Rect Target, int Rotation);

internal sealed record PrintSheet(IReadOnlyList<PagePlacement> Pages);

internal sealed record PrintLayoutResult(bool Landscape, PaperGeometry Paper, IReadOnlyList<PrintSheet> Sheets);

internal static class PrintLayout
{
    public static readonly int[] PagesPerSheetChoices = { 1, 2, 4, 6, 9, 16 };

    /// <summary>Gap between pages on a sheet with several pages, in points (about 3 mm).</summary>
    private const double CellGap = 8.5;

    /// <summary>Rotation for pages turned to fit the paper (90° counter-clockwise, like a landscape printout).</summary>
    public const int AutoRotation = 3;

    // ------------------------------------------------------------------ page selection

    /// <summary>
    /// Parses a page range such as "1-3, 5, 8-" (1-based, as typed by the user) into 0-based page
    /// indices in the given order. Returns null and an error message for invalid input.
    /// </summary>
    public static List<int>? ParsePageRange(string text, int pageCount, out string? error)
    {
        error = null;
        var result = new List<int>();
        var parts = text.Split(new[] { ',', ';' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            error = "Bitte die zu druckenden Seiten angeben, z. B. 1-3, 5.";
            return null;
        }
        foreach (var raw in parts)
        {
            var part = raw.Replace(" ", "").Replace('–', '-').Replace('—', '-');
            int dash = part.IndexOf('-');
            int from, to;
            if (dash < 0)
            {
                if (!TryParsePage(part, out from)) return Invalid(raw, out error);
                to = from;
            }
            else
            {
                string a = part[..dash], b = part[(dash + 1)..];
                if (b.Contains('-')) return Invalid(raw, out error);
                if (a.Length == 0) from = 1;
                else if (!TryParsePage(a, out from)) return Invalid(raw, out error);
                if (b.Length == 0) to = pageCount;
                else if (!TryParsePage(b, out to)) return Invalid(raw, out error);
                if (a.Length == 0 && b.Length == 0) return Invalid(raw, out error);
            }
            foreach (int page in new[] { from, to })
            {
                if (page < 1 || page > pageCount)
                {
                    error = pageCount == 1
                        ? $"Seite {page} gibt es nicht – das Dokument hat nur eine Seite."
                        : $"Seite {page} gibt es nicht – das Dokument hat {pageCount} Seiten.";
                    return null;
                }
            }
            int step = to >= from ? 1 : -1;
            for (int p = from; ; p += step)
            {
                result.Add(p - 1);
                if (p == to) break;
            }
        }
        return result;
    }

    private static bool TryParsePage(string s, out int page) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out page);

    private static List<int>? Invalid(string part, out string? error)
    {
        error = $"„{part}“ ist keine gültige Seitenangabe. Beispiel: 1-3, 5, 8-";
        return null;
    }

    /// <summary>Applies the odd/even subset (by page number) and the order.</summary>
    public static List<int> ApplySubset(IEnumerable<int> pages, PageSubset subset, bool reverse)
    {
        var list = subset switch
        {
            PageSubset.Odd => pages.Where(i => i % 2 == 0).ToList(),  // page numbers 1, 3, 5 …
            PageSubset.Even => pages.Where(i => i % 2 == 1).ToList(), // page numbers 2, 4, 6 …
            _ => pages.ToList(),
        };
        if (reverse) list.Reverse();
        return list;
    }

    // ------------------------------------------------------------------ layout

    /// <param name="pageSize">Page size in points (including the page's own /Rotate).</param>
    /// <param name="pages">0-based page indices in print order.</param>
    /// <param name="portrait">Paper geometry for portrait orientation.</param>
    /// <param name="landscape">Paper geometry for landscape orientation.</param>
    public static PrintLayoutResult Build(Func<int, Size> pageSize, IReadOnlyList<int> pages, PrintLayoutOptions options,
        PaperGeometry portrait, PaperGeometry landscape)
    {
        int perSheet = PagesPerSheetChoices.Contains(options.PagesPerSheet) ? options.PagesPerSheet : 1;
        bool autoRotate = options.Orientation == OrientationMode.Auto;

        bool useLandscape = options.Orientation switch
        {
            OrientationMode.Landscape => true,
            OrientationMode.Portrait => false,
            // Several pages per sheet: the paper orientation that shows the pages biggest.
            _ when perSheet > 1 && pages.Count > 0 => PreferLandscape(pageSize(pages[0]), portrait, landscape, perSheet),
            // One page per sheet: portrait paper, landscape pages are turned (Acrobat's "auto portrait/landscape").
            _ => false,
        };
        var paper = useLandscape ? landscape : portrait;

        var sheets = new List<PrintSheet>();
        for (int start = 0; start < pages.Count; start += perSheet)
        {
            var placements = new List<PagePlacement>();
            if (perSheet == 1)
            {
                placements.Add(PlaceSingle(pages[start], pageSize(pages[start]), paper, options, autoRotate));
            }
            else
            {
                var cells = Cells(paper, perSheet);
                for (int k = 0; k < perSheet && start + k < pages.Count; k++)
                    placements.Add(PlaceInCell(pages[start + k], pageSize(pages[start + k]), cells[k], autoRotate));
            }
            sheets.Add(new PrintSheet(placements));
        }
        return new PrintLayoutResult(useLandscape, paper, sheets);
    }

    private static bool IsLandscape(Size s) => s.Width > s.Height;
    private static Size Swap(Size s) => new(s.Height, s.Width);

    private static PagePlacement PlaceSingle(int index, Size size, PaperGeometry paper, PrintLayoutOptions options, bool autoRotate)
    {
        int rotation = 0;
        bool paperLandscape = paper.Width > paper.Height;
        if (autoRotate && size.Width != size.Height && IsLandscape(size) != paperLandscape)
        {
            rotation = AutoRotation;
            size = Swap(size);
        }

        var printable = paper.Printable;
        double fit = Math.Min(printable.Width / size.Width, printable.Height / size.Height);
        double scale = options.Scaling switch
        {
            PageScaling.Fit => fit,
            PageScaling.ShrinkOversized => Math.Min(1.0, fit),
            PageScaling.Custom => Math.Clamp(options.CustomScale, 0.01, 10),
            _ => 1.0,
        };
        double w = size.Width * scale, h = size.Height * scale;

        Rect target;
        if (options.Scaling == PageScaling.Fit || (options.Scaling == PageScaling.ShrinkOversized && fit < 1.0))
        {
            target = new Rect(printable.X + (printable.Width - w) / 2, printable.Y + (printable.Height - h) / 2, w, h);
        }
        else
        {
            // Centred on the paper, so a 100 % printout keeps the original position. If the page
            // fits into the printable area but the margins are uneven, move it inside.
            double x = (paper.Width - w) / 2, y = (paper.Height - h) / 2;
            // (Max/Min instead of Math.Clamp: rounding may make the bounds cross by a hair.)
            if (w <= printable.Width + 1e-6) x = Math.Max(printable.Left, Math.Min(x, printable.Right - w));
            if (h <= printable.Height + 1e-6) y = Math.Max(printable.Top, Math.Min(y, printable.Bottom - h));
            target = new Rect(x, y, w, h);
        }
        return new PagePlacement(index, target, rotation);
    }

    private static PagePlacement PlaceInCell(int index, Size size, Rect cell, bool autoRotate)
    {
        int rotation = 0;
        if (autoRotate && size.Width != size.Height && IsLandscape(size) != (cell.Width > cell.Height))
        {
            rotation = AutoRotation;
            size = Swap(size);
        }
        double scale = Math.Min(cell.Width / size.Width, cell.Height / size.Height);
        double w = size.Width * scale, h = size.Height * scale;
        return new PagePlacement(index, new Rect(cell.X + (cell.Width - w) / 2, cell.Y + (cell.Height - h) / 2, w, h), rotation);
    }

    /// <summary>Grid of a sheet: on landscape paper more columns than rows, on portrait paper the other way round.</summary>
    public static (int Columns, int Rows) Grid(int perSheet, bool landscapePaper)
    {
        (int a, int b) = perSheet switch
        {
            2 => (2, 1),
            4 => (2, 2),
            6 => (3, 2),
            9 => (3, 3),
            16 => (4, 4),
            _ => (1, 1),
        };
        return landscapePaper ? (a, b) : (b, a);
    }

    /// <summary>Cells in reading order (left to right, top to bottom).</summary>
    private static List<Rect> Cells(PaperGeometry paper, int perSheet)
    {
        var (cols, rows) = Grid(perSheet, paper.Width > paper.Height);
        var p = paper.Printable;
        double cw = Math.Max(1, (p.Width - (cols - 1) * CellGap) / cols);
        double ch = Math.Max(1, (p.Height - (rows - 1) * CellGap) / rows);
        var cells = new List<Rect>(cols * rows);
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                cells.Add(new Rect(p.X + c * (cw + CellGap), p.Y + r * (ch + CellGap), cw, ch));
        return cells;
    }

    /// <summary>
    /// Paper orientation for several pages per sheet: the one that shows the pages biggest. When
    /// both are about equal (e.g. 2 portrait pages: side by side on landscape paper, or turned and
    /// stacked on portrait paper), the one where the pages need not be turned wins, like in Word.
    /// </summary>
    private static bool PreferLandscape(Size page, PaperGeometry portrait, PaperGeometry landscape, int perSheet)
    {
        var (ps, pTurned) = NUpScale(page, portrait, perSheet);
        var (ls, lTurned) = NUpScale(page, landscape, perSheet);
        if (Math.Abs(ls - ps) <= 0.01 * Math.Max(ls, ps)) return pTurned && !lTurned;
        return ls > ps;
    }

    private static (double Scale, bool Turned) NUpScale(Size page, PaperGeometry paper, int perSheet)
    {
        var cell = Cells(paper, perSheet)[0];
        double upright = Math.Min(cell.Width / page.Width, cell.Height / page.Height);
        double turned = Math.Min(cell.Width / page.Height, cell.Height / page.Width);
        bool needsTurn = page.Width != page.Height && IsLandscape(page) != (cell.Width > cell.Height);
        // PlaceInCell turns a page whenever its orientation differs from the cell's.
        return needsTurn ? (turned, true) : (upright, false);
    }
}
