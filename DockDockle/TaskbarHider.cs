using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace DockDockle;

/// <summary>
/// タスクバーを非表示にする。表示領域(最大化の範囲)も空くよう、Windows の「自動的に隠す」にしたうえで
/// ウィンドウを隠す。スタートメニューなどで表示し直されるので、定期的に隠し直す。
/// 解除と終了のときは、元の状態に戻す。
/// </summary>
internal static class TaskbarHider
{
    private const uint ABM_GETSTATE = 4, ABM_SETSTATE = 10;
    private const int ABS_AUTOHIDE = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage, uEdge;
        public int left, top, right, bottom;
        public IntPtr lParam;
    }

    [DllImport("shell32.dll")]
    private static extern IntPtr SHAppBarMessage(uint message, ref APPBARDATA data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string className, string? title);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    private static DispatcherTimer? _timer;

    public static void Apply(bool hide)
    {
        if (!hide)
        {
            Restore();
            return;
        }
        // 元の状態は一度だけ保存する(異常終了の後でも戻せるように、設定ファイルに残す)
        if (App.Settings.TaskbarStateBeforeHide == null)
        {
            var data = NewData(IntPtr.Zero);
            App.Settings.TaskbarStateBeforeHide = (int)SHAppBarMessage(ABM_GETSTATE, ref data);
            App.Settings.Save();
        }
        if (_timer == null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _timer.Tick += (_, _) => Hide();
        }
        _timer.Start();
        Hide();
    }

    /// <summary>非表示にする前の状態に戻す(非表示にしていなければ何もしない)。</summary>
    public static void Restore()
    {
        _timer?.Stop();
        if (App.Settings.TaskbarStateBeforeHide is not { } state) return;
        foreach (var bar in Taskbars()) NativeMethods.ShowWindow(bar, NativeMethods.SW_SHOWNOACTIVATE);
        SetState(state);
        App.Settings.TaskbarStateBeforeHide = null;
        App.Settings.Save();
    }

    private static void Hide()
    {
        var data = NewData(IntPtr.Zero);
        int state = (int)SHAppBarMessage(ABM_GETSTATE, ref data);
        if ((state & ABS_AUTOHIDE) == 0) SetState(state | ABS_AUTOHIDE);
        foreach (var bar in Taskbars())
            if (IsWindowVisible(bar)) NativeMethods.ShowWindow(bar, NativeMethods.SW_HIDE);
    }

    private static APPBARDATA NewData(IntPtr hwnd) => new() { cbSize = (uint)Marshal.SizeOf<APPBARDATA>(), hWnd = hwnd };

    private static void SetState(int state)
    {
        var data = NewData(FindWindowExW(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", null));
        data.lParam = new IntPtr(state);
        SHAppBarMessage(ABM_SETSTATE, ref data);
    }

    /// <summary>メインと、2 台目以降の画面のタスクバー。</summary>
    private static IEnumerable<IntPtr> Taskbars()
    {
        foreach (var name in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
            for (var h = FindWindowExW(IntPtr.Zero, IntPtr.Zero, name, null); h != IntPtr.Zero;
                 h = FindWindowExW(IntPtr.Zero, h, name, null))
                yield return h;
    }
}
