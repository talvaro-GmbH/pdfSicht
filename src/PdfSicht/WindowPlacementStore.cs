using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace PdfSicht;

/// <summary>
/// Remembers position, size and maximized state of the main window across sessions
/// (HKCU\Software\PdfSicht\Window); Windows does not do this for desktop applications.
/// Uses Get/SetWindowPlacement: physical pixels, so it works across monitors with different
/// scaling, and it keeps the "normal" bounds of a maximized window. The last window closed wins.
/// </summary>
internal static partial class WindowPlacementStore
{
    private const string KeyPath = @"Software\PdfSicht\Window";

    /// <summary>The test harness switches this off so test runs neither use nor overwrite the user's position.</summary>
    internal static bool Enabled = true;

    private readonly record struct Saved(RECT Normal, bool Maximized);

    /// <summary>
    /// Call from the window's constructor. <paramref name="maximizedOverride"/> reports the state to
    /// remember while the window is in a special mode (full screen), or null for the real state.
    /// </summary>
    public static void Attach(Window window, Func<bool?> maximizedOverride)
    {
        if (!Enabled) return;
        var saved = Load();
        if (saved?.Maximized == true) window.WindowState = WindowState.Maximized;
        window.SourceInitialized += (_, _) => Restore(window, saved);
        window.Closing += (_, _) => Save(window, maximizedOverride());
    }

    // ------------------------------------------------------------------ restore

    /// <summary>Runs after WPF created the (still hidden) window and applied its default position.</summary>
    private static void Restore(Window window, Saved? saved)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (saved is { } s)
            {
                var wp = WINDOWPLACEMENT.Create();
                if (GetWindowPlacement(hwnd, ref wp))
                {
                    wp.flags = 0;
                    wp.showCmd = SW_HIDE; // WPF shows the window itself, normal or maximized
                    wp.rcNormalPosition = s.Normal;
                    SetWindowPlacement(hwnd, ref wp);
                    // Moving onto a monitor with different scaling makes the window rescale itself
                    // (WM_DPICHANGED); the second call puts the exact saved bounds back.
                    SetWindowPlacement(hwnd, ref wp);
                }
            }
            if (window.WindowState != WindowState.Maximized)
            {
                KeepReachable(hwnd);
                CascadeFromOtherInstances(hwnd);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Restoring the window position failed: " + ex.Message);
        }
    }

    /// <summary>
    /// After a monitor was removed or the resolution changed, the saved bounds may lie (partly)
    /// outside every screen: shrink and move the window so its title bar can be grabbed.
    /// Small overhangs (invisible resize borders, snapped windows) are left alone.
    /// </summary>
    private static void KeepReachable(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var r)) return;
        var wa = WorkArea(hwnd);
        int tolerance = Scale(hwnd, 16);
        int grip = Scale(hwnd, 120);

        int width = r.Width > wa.Width + tolerance ? wa.Width : r.Width;
        int height = r.Height > wa.Height + tolerance ? wa.Height : r.Height;
        int left = width != r.Width ? wa.Left : Math.Clamp(r.Left, wa.Left - width + grip, wa.Right - grip);
        int top = Math.Clamp(r.Top, wa.Top - tolerance, wa.Bottom - Scale(hwnd, 40));
        if (top < wa.Top) top = r.Top; // within tolerance: keep as is
        if (top + height > wa.Bottom + tolerance) top = Math.Max(wa.Top, wa.Bottom - height);

        if (left != r.Left || top != r.Top || width != r.Width || height != r.Height)
            SetWindowPos(hwnd, IntPtr.Zero, left, top, width, height, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>
    /// Every window opens at the remembered position; when another PdfSicht window already sits
    /// exactly there, move this one down and right so they do not cover each other completely.
    /// </summary>
    private static void CascadeFromOtherInstances(IntPtr hwnd)
    {
        var occupied = OtherInstanceWindowOrigins();
        if (occupied.Count == 0 || !GetWindowRect(hwnd, out var r)) return;

        int step = Scale(hwnd, 32);
        int near = Scale(hwnd, 6);
        int offset = 0;
        for (int i = 0; i < 20 && occupied.Any(p => Math.Abs(p.X - (r.Left + offset)) <= near &&
                                                     Math.Abs(p.Y - (r.Top + offset)) <= near); i++)
            offset += step;
        if (offset == 0) return;

        var wa = WorkArea(hwnd);
        int dx = Math.Max(0, Math.Min(offset, wa.Right - r.Right));
        int dy = Math.Max(0, Math.Min(offset, wa.Bottom - r.Bottom));
        if (dx == 0 && dy == 0) return;
        SetWindowPos(hwnd, IntPtr.Zero, r.Left + dx, r.Top + dy, 0, 0, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOSIZE);
    }

    /// <summary>Top-left corners of the visible, non-maximized windows of other PdfSicht processes.</summary>
    private static List<POINT> OtherInstanceWindowOrigins()
    {
        var result = new List<POINT>();
        using var self = Process.GetCurrentProcess();
        foreach (var p in Process.GetProcessesByName(self.ProcessName))
        {
            using (p)
            {
                try
                {
                    if (p.Id == self.Id) continue;
                    var h = p.MainWindowHandle;
                    if (h == IntPtr.Zero || !IsWindowVisible(h) || IsIconic(h) || IsZoomed(h)) continue;
                    if (GetWindowRect(h, out var r)) result.Add(new POINT { X = r.Left, Y = r.Top });
                }
                catch (Exception) { /* process exited meanwhile */ }
            }
        }
        return result;
    }

    private static RECT WorkArea(IntPtr hwnd)
    {
        var mi = MONITORINFO.Create();
        GetMonitorInfo(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), ref mi);
        return mi.rcWork;
    }

    private static int Scale(IntPtr hwnd, int px)
    {
        uint dpi = GetDpiForWindow(hwnd);
        return dpi == 0 ? px : (int)Math.Round(px * dpi / 96.0);
    }

    // ------------------------------------------------------------------ persistence

    private static void Save(Window window, bool? maximizedOverride)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            var wp = WINDOWPLACEMENT.Create();
            if (!GetWindowPlacement(hwnd, ref wp)) return;
            bool maximized = maximizedOverride ?? (wp.showCmd == SW_SHOWMAXIMIZED ||
                (wp.showCmd == SW_SHOWMINIMIZED && (wp.flags & WPF_RESTORETOMAXIMIZED) != 0));
            var n = wp.rcNormalPosition;
            // A window docked with Snap (drag to the screen edge, Win+arrow, snap layouts) counts as
            // "normal", but rcNormalPosition still holds its bounds from before snapping. Remember
            // where it actually is instead (screen coordinates, converted to workspace coordinates).
            if (maximizedOverride == null && wp.showCmd == SW_SHOWNORMAL && GetWindowRect(hwnd, out var actual))
            {
                var mi = MONITORINFO.Create();
                if (GetMonitorInfo(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), ref mi))
                {
                    int dx = mi.rcWork.Left - mi.rcMonitor.Left, dy = mi.rcWork.Top - mi.rcMonitor.Top;
                    n = new RECT { Left = actual.Left - dx, Top = actual.Top - dy, Right = actual.Right - dx, Bottom = actual.Bottom - dy };
                }
            }
            if (n.Width <= 0 || n.Height <= 0) return;

            using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
            key.SetValue("Left", n.Left);
            key.SetValue("Top", n.Top);
            key.SetValue("Right", n.Right);
            key.SetValue("Bottom", n.Bottom);
            key.SetValue("Maximized", maximized ? 1 : 0);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Saving the window position failed: " + ex.Message);
        }
    }

    private static Saved? Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            if (key == null) return null;
            if (key.GetValue("Left") is not int l || key.GetValue("Top") is not int t ||
                key.GetValue("Right") is not int r || key.GetValue("Bottom") is not int b) return null;
            var rect = new RECT { Left = l, Top = t, Right = r, Bottom = b };
            if (rect.Width < 200 || rect.Height < 150) return null;
            return new Saved(rect, key.GetValue("Maximized") is int m && m != 0);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ Win32

    private const int SW_HIDE = 0;
    private const int SW_SHOWNORMAL = 1;
    private const int SW_SHOWMINIMIZED = 2;
    private const int SW_SHOWMAXIMIZED = 3;
    private const int WPF_RESTORETOMAXIMIZED = 2;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length;
        public int flags;
        public int showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;

        public static WINDOWPLACEMENT Create() => new() { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;

        public static MONITORINFO Create() => new() { cbSize = Marshal.SizeOf<MONITORINFO>() };
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [LibraryImport("user32.dll")]
    private static partial IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsZoomed(IntPtr hWnd);
}
