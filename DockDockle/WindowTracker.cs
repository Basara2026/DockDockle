using System.Runtime.InteropServices;
using System.Text;

namespace DockDockle;

/// <summary>Dock に表示する対象のウィンドウ(タスクバーに並ぶ種類のウィンドウ)。</summary>
internal sealed record WinInfo(IntPtr Hwnd, string Key, string ExePath, string? Aumid, string Title, bool Minimized);

internal static class WindowTracker
{
    private static readonly uint OwnPid = (uint)Environment.ProcessId;

    public static List<WinInfo> Enumerate()
    {
        var list = new List<WinInfo>();
        var cache = new Dictionary<uint, string?>();
        NativeMethods.EnumWindows((h, _) =>
        {
            if (TryGetInfo(h, cache, out var info)) list.Add(info);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static bool TryGetInfo(IntPtr hwnd, Dictionary<uint, string?>? cache, out WinInfo info)
    {
        info = default!;
        if (!NativeMethods.IsWindowVisible(hwnd)) return false;

        long ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        bool appWindow = (ex & NativeMethods.WS_EX_APPWINDOW) != 0;
        if (!appWindow)
        {
            if (NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != IntPtr.Zero) return false;
            if ((ex & NativeMethods.WS_EX_TOOLWINDOW) != 0) return false;
        }
        if (NativeMethods.GetWindowTextLength(hwnd) == 0) return false;
        if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return false;

        var sb = new StringBuilder(256);
        NativeMethods.GetClassName(hwnd, sb, sb.Capacity);
        string cls = sb.ToString();
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow") return false;

        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == OwnPid) return false;

        string? path;
        if (cache != null)
        {
            if (!cache.TryGetValue(pid, out path))
            {
                path = ProcessHelper.GetProcessPath(pid);
                cache[pid] = path;
            }
        }
        else
        {
            path = ProcessHelper.GetProcessPath(pid);
        }
        if (path == null) return false;

        string? aumid = null;
        string key;
        if (string.Equals(System.IO.Path.GetFileName(path), "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            aumid = GetWindowAumid(hwnd);
            key = aumid != null ? "uwp:" + aumid.ToLowerInvariant() : "uwp:" + hwnd.ToInt64();
        }
        else
        {
            key = path.ToLowerInvariant();
        }

        sb.Clear();
        NativeMethods.GetWindowText(hwnd, sb, sb.Capacity);
        info = new WinInfo(hwnd, key, path, aumid, sb.ToString(), NativeMethods.IsIconic(hwnd));
        return true;
    }

    private static string? GetWindowAumid(IntPtr hwnd)
    {
        try
        {
            Guid iid = new("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99");
            if (NativeMethods.SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) != 0 || store == null) return null;
            try
            {
                var key = new NativeMethods.PROPERTYKEY { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };
                if (store.GetValue(ref key, out var pv) != 0) return null;
                try
                {
                    return pv.vt == 31 && pv.p != IntPtr.Zero ? Marshal.PtrToStringUni(pv.p) : null; // VT_LPWSTR
                }
                finally
                {
                    NativeMethods.PropVariantClear(ref pv);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(store);
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>ピン留め項目・実行中項目の照合キー(実行ファイルのパス、またはストアアプリの AUMID)。</summary>
    public static string KeyForPath(string target)
    {
        const string prefix = @"shell:appsfolder\";
        if (target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return "uwp:" + target.Substring(prefix.Length).ToLowerInvariant();
        return target.ToLowerInvariant();
    }
}
