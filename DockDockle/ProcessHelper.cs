using System.Diagnostics;
using System.Text;

namespace DockDockle;

internal static class ProcessHelper
{
    public static string? GetProcessPath(uint pid)
    {
        IntPtr h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int len = sb.Capacity;
            return NativeMethods.QueryFullProcessImageName(h, 0, sb, ref len) ? sb.ToString() : null;
        }
        finally
        {
            NativeMethods.CloseHandle(h);
        }
    }

    /// <summary>起動中プロセスの実行ファイルパス一覧。</summary>
    public static HashSet<string> GetRunningExePaths()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                var path = GetProcessPath((uint)p.Id);
                if (path != null) set.Add(path);
            }
            catch
            {
            }
            finally
            {
                p.Dispose();
            }
        }
        return set;
    }

    /// <summary>指定した実行ファイルのウィンドウ(最前面にあるもの)を前面に出す。無ければ false。</summary>
    public static bool ActivateWindowOf(string exePath)
    {
        IntPtr found = IntPtr.Zero;
        var cache = new Dictionary<uint, string?>();
        var sb = new StringBuilder(256);

        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hWnd)) return true;
            if (NativeMethods.GetWindow(hWnd, NativeMethods.GW_OWNER) != IntPtr.Zero) return true;
            long ex = NativeMethods.GetWindowLongPtr(hWnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            if ((ex & NativeMethods.WS_EX_TOOLWINDOW) != 0) return true;
            if (NativeMethods.GetWindowTextLength(hWnd) == 0) return true;
            if (NativeMethods.DwmGetWindowAttribute(hWnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;

            sb.Clear();
            NativeMethods.GetClassName(hWnd, sb, sb.Capacity);
            string cls = sb.ToString();
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return true;

            NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
            if (!cache.TryGetValue(pid, out var path))
            {
                path = GetProcessPath(pid);
                cache[pid] = path;
            }
            if (path != null && string.Equals(path, exePath, StringComparison.OrdinalIgnoreCase))
            {
                found = hWnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        if (found == IntPtr.Zero) return false;

        if (NativeMethods.IsIconic(found)) NativeMethods.ShowWindow(found, NativeMethods.SW_RESTORE);

        IntPtr fg = NativeMethods.GetForegroundWindow();
        uint fgThread = fg == IntPtr.Zero ? 0 : NativeMethods.GetWindowThreadProcessId(fg, out _);
        uint cur = NativeMethods.GetCurrentThreadId();
        bool attached = false;
        if (fgThread != 0 && fgThread != cur) attached = NativeMethods.AttachThreadInput(cur, fgThread, true);
        NativeMethods.BringWindowToTop(found);
        NativeMethods.SetForegroundWindow(found);
        if (attached) NativeMethods.AttachThreadInput(cur, fgThread, false);
        return true;
    }

    /// <summary>指定したウィンドウを前面に出す(最小化されていれば元に戻す)。</summary>
    public static void ActivateWindow(IntPtr hwnd)
    {
        if (NativeMethods.IsIconic(hwnd)) NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);

        IntPtr fg = NativeMethods.GetForegroundWindow();
        uint fgThread = fg == IntPtr.Zero ? 0 : NativeMethods.GetWindowThreadProcessId(fg, out _);
        uint cur = NativeMethods.GetCurrentThreadId();
        bool attached = false;
        if (fgThread != 0 && fgThread != cur) attached = NativeMethods.AttachThreadInput(cur, fgThread, true);
        NativeMethods.BringWindowToTop(hwnd);
        NativeMethods.SetForegroundWindow(hwnd);
        if (attached) NativeMethods.AttachThreadInput(cur, fgThread, false);
    }

    /// <summary>前面のウィンドウが全画面表示(動画・ゲーム・F11 など)かどうか。</summary>
    public static bool IsForegroundFullScreen(IntPtr ownWindow)
    {
        IntPtr h = NativeMethods.GetForegroundWindow();
        if (h == IntPtr.Zero || h == ownWindow) return false;

        // DockDockle 自身のウィンドウ(ファン表示・プレビュー・設定など)は対象外
        NativeMethods.GetWindowThreadProcessId(h, out uint pid);
        if (pid == (uint)Environment.ProcessId) return false;

        var sb = new StringBuilder(256);
        NativeMethods.GetClassName(h, sb, sb.Capacity);
        string cls = sb.ToString();
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;

        // タイトルバーを持つウィンドウ(通常の最大化など)は全画面扱いにしない
        long style = NativeMethods.GetWindowLongPtr(h, NativeMethods.GWL_STYLE).ToInt64();
        if ((style & NativeMethods.WS_CAPTION) == NativeMethods.WS_CAPTION) return false;

        if (!NativeMethods.GetWindowRect(h, out var r)) return false;
        IntPtr mon = NativeMethods.MonitorFromWindow(h, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var mi = new NativeMethods.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(mon, ref mi)) return false;

        return r.Left <= mi.rcMonitor.Left && r.Top <= mi.rcMonitor.Top
            && r.Right >= mi.rcMonitor.Right && r.Bottom >= mi.rcMonitor.Bottom;
    }
}
