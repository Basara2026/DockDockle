using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace DockDockle;

/// <summary>Shell_NotifyIcon による常駐アイコン(WinForms 不使用)。</summary>
internal sealed class TrayIcon : IDisposable
{
    private const int WM_APP_TRAY = 0x8000 + 1;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;
    private const uint NIM_ADD = 0, NIM_DELETE = 2;
    private const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;

    private readonly HwndSource _source;
    private readonly IntPtr _hIcon;
    private readonly uint _taskbarCreated;
    private readonly string _tip;
    private bool _added;

    /// <summary>DockDockle 自身のトレイアイコン(Dock に表示するために参照する)</summary>
    public static TrayIcon? Current { get; private set; }
    public IntPtr Handle => _source.Handle;
    public IntPtr IconHandle => _hIcon;
    public string Tip => _tip;
    public uint CallbackMessage => (uint)WM_APP_TRAY;

    public event Action? LeftClick;
    public event Action? RightClick;

    public TrayIcon(string tip)
    {
        _tip = tip;
        _taskbarCreated = NativeMethods.RegisterWindowMessage("TaskbarCreated");

        var p = new HwndSourceParameters("DockDockleTray") { Width = 0, Height = 0, WindowStyle = 0 };
        _source = new HwndSource(p);
        _source.AddHook(WndProc);

        var large = new IntPtr[1];
        var small = new IntPtr[1];
        string exe = Environment.ProcessPath ?? "";
        NativeMethods.ExtractIconEx(exe, 0, large, small, 1);
        _hIcon = small[0] != IntPtr.Zero ? small[0] : large[0];
        if (small[0] != IntPtr.Zero && large[0] != IntPtr.Zero) NativeMethods.DestroyIcon(large[0]);

        Add();
        Current = this;
    }

    private NativeMethods.NOTIFYICONDATA Data() => new()
    {
        cbSize = Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
        hWnd = _source.Handle,
        uID = 1,
        uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = WM_APP_TRAY,
        hIcon = _hIcon,
        szTip = _tip,
        szInfo = "",
        szInfoTitle = "",
    };

    private void Add()
    {
        var d = Data();
        // 再登録の依頼で登録済みのまま呼ばれた場合は失敗するので、登録済みの状態は保つ
        _added = NativeMethods.Shell_NotifyIcon(NIM_ADD, ref d) || _added;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_APP_TRAY)
        {
            int m = (int)(lParam.ToInt64() & 0xFFFF);
            if (m == WM_RBUTTONUP) RightClick?.Invoke();
            else if (m == WM_LBUTTONUP) LeftClick?.Invoke();
            handled = true;
        }
        else if (_taskbarCreated != 0 && (uint)msg == _taskbarCreated)
        {
            Add(); // エクスプローラー再起動時にアイコンを再登録
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (Current == this) Current = null;
        if (_added)
        {
            var d = Data();
            NativeMethods.Shell_NotifyIcon(NIM_DELETE, ref d);
            _added = false;
        }
        _source.RemoveHook(WndProc);
        _source.Dispose();
        if (_hIcon != IntPtr.Zero) NativeMethods.DestroyIcon(_hIcon);
    }
}
