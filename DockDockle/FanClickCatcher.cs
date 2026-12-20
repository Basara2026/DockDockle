using System.Runtime.InteropServices;

namespace DockDockle;

/// <summary>
/// ファン表示の「外側のクリックで閉じる」ための、画面いっぱいの透明に近いウィンドウ。
/// ファン本体の WPF ウィンドウは中身の範囲だけの大きさにして(画面いっぱいの透過 WPF ウィンドウは作るのに時間がかかる)、
/// 外側のクリックは、この描画をしない素の Win32 ウィンドウで受ける。クリックは受け取って閉じるだけで、下のウィンドウへは渡さない
/// (これまでと同じ動き)。一度作ったものを使い回す。
/// </summary>
internal static class FanClickCatcher
{
    private const string ClassName = "DockDockleFanCatcher";
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x8000000;
    private const uint LWA_ALPHA = 2;
    private const uint SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;
    private const uint WM_ERASEBKGND = 0x14, WM_MOUSEACTIVATE = 0x21;
    private const uint WM_LBUTTONDOWN = 0x201, WM_RBUTTONDOWN = 0x204, WM_MBUTTONDOWN = 0x207, WM_XBUTTONDOWN = 0x20B;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr MA_NOACTIVATE = new(3);

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEX cls);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string cls, string? title, uint style, int x, int y, int w, int h,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr instance, IntPtr name);
    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int obj);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    private static IntPtr _hwnd;
    private static WndProcDelegate? _proc;   // ネイティブから呼ばれ続けるので、参照を保持しておく
    private static object? _owner;
    private static Action? _onClick;

    /// <summary>範囲(画面のピクセル座標)を覆って表示する。ファン本体のウィンドウを表示する「前」に呼ぶ(あとから表示した方が手前になる)。</summary>
    public static void Show(object owner, NativeMethods.RECT areaPx, Action onClick)
    {
        try
        {
            if (!EnsureCreated()) return;
            _owner = owner;
            _onClick = onClick;
            SetWindowPos(_hwnd, HWND_TOPMOST, areaPx.Left, areaPx.Top, areaPx.Right - areaPx.Left, areaPx.Bottom - areaPx.Top,
                SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }
        catch
        {
        }
    }

    /// <summary>owner が表示させたものなら隠す(別のファンがすでに表示を引き継いでいたら、何もしない)。</summary>
    public static void Hide(object owner)
    {
        if (_hwnd == IntPtr.Zero || !ReferenceEquals(_owner, owner)) return;
        _owner = null;
        _onClick = null;
        ShowWindow(_hwnd, 0 /* SW_HIDE */);
    }

    private static bool EnsureCreated()
    {
        if (_hwnd != IntPtr.Zero) return true;

        _proc = WndProc;
        IntPtr instance = GetModuleHandleW(null);
        var cls = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = instance,
            hCursor = LoadCursorW(IntPtr.Zero, new IntPtr(32512) /* IDC_ARROW */),
            hbrBackground = GetStockObject(4 /* BLACK_BRUSH */),
            lpszClassName = ClassName,
        };
        RegisterClassExW(ref cls);   // すでに登録済みなら失敗するが、そのまま使える

        _hwnd = CreateWindowExW(WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE,
            ClassName, null, WS_POPUP, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) return false;

        // ほぼ透明(アルファ 1)。完全に透明にするとクリックを受け取れなくなることがあるので、1 にしておく
        SetLayeredWindowAttributes(_hwnd, 0, 1, LWA_ALPHA);
        return true;
    }

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_MOUSEACTIVATE:
                return MA_NOACTIVATE;
            case WM_ERASEBKGND:
                return new IntPtr(1);
            case WM_LBUTTONDOWN:
            case WM_RBUTTONDOWN:
            case WM_MBUTTONDOWN:
            case WM_XBUTTONDOWN:
                try { _onClick?.Invoke(); } catch { }
                return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }
}
