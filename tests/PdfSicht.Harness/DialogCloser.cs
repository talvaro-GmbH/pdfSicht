using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

/// <summary>Finds a native dialog that this process opened (e.g. a printer driver's settings) and confirms it.</summary>
internal static class DialogCloser
{
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const uint WM_COMMAND = 0x0111;
    private const int IDOK = 1;

    public static HashSet<IntPtr> TopLevelWindows()
    {
        var set = new HashSet<IntPtr>();
        uint me = (uint)Environment.ProcessId;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == me) set.Add(h);
            return true;
        }, IntPtr.Zero);
        return set;
    }

    /// <summary>Waits for a new visible top-level window of this process and sends it OK. Returns its class/title.</summary>
    public static string? CloseNewDialog(HashSet<IntPtr> known, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            Thread.Sleep(300);
            foreach (var h in TopLevelWindows())
            {
                if (known.Contains(h) || !IsWindowVisible(h)) continue;
                var cls = new StringBuilder(256);
                var title = new StringBuilder(256);
                GetClassName(h, cls, cls.Capacity);
                GetWindowText(h, title, title.Capacity);
                if (cls.ToString().StartsWith("HwndWrapper", StringComparison.Ordinal)) continue; // WPF window
                Thread.Sleep(700); // let the dialog finish initialising
                PostMessage(h, WM_COMMAND, (IntPtr)IDOK, IntPtr.Zero);
                return $"{cls} '{title}'";
            }
        }
        return null;
    }
}
