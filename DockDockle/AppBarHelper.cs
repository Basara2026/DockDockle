using System.Runtime.InteropServices;

namespace DockDockle;

/// <summary>
/// 画面の端を「アプリバー」として登録し、他のウィンドウ(最大化など)が Dock に重ならないようにする。
/// 登録した分だけ、Windows の作業領域が小さくなる。
/// </summary>
internal sealed class AppBarHelper
{
    private const uint ABM_NEW = 0, ABM_REMOVE = 1, ABM_QUERYPOS = 2, ABM_SETPOS = 3;
    /// <summary>アプリバーの通知を受け取るメッセージ(WM_APP + 45)</summary>
    public const int CallbackMessage = 0x8000 + 45;

    private bool _registered;
    private IntPtr _hwnd;
    private DockPosition _pos;
    private NativeMethods.RECT _lastRc;
    private int _reservedPx;

    private static uint EdgeOf(DockPosition p) => p switch
    {
        DockPosition.Left => 0,
        DockPosition.Top => 1,
        DockPosition.Right => 2,
        _ => 3,
    };

    /// <summary>作業領域から外れている分を、作業領域に足し戻す(自分の Dock の位置を決めるときに使う)。</summary>
    public void AddBack(ref NativeMethods.RECT work)
    {
        if (!_registered || _reservedPx <= 0) return;
        switch (_pos)
        {
            case DockPosition.Left: work.Left -= _reservedPx; break;
            case DockPosition.Right: work.Right += _reservedPx; break;
            case DockPosition.Top: work.Top -= _reservedPx; break;
            default: work.Bottom += _reservedPx; break;
        }
    }

    /// <summary>エクスプローラーの再起動などで登録が消えたとき、次の Update で取り直す。</summary>
    public void ForgetRegistration()
    {
        _registered = false;
        _reservedPx = 0;
        _lastRc = default;
    }

    public void Update(IntPtr hwnd, DockPosition pos, int thicknessPx, NativeMethods.RECT monitor)
    {
        if (thicknessPx <= 0) { Remove(); return; }
        if (_registered && (_pos != pos || _hwnd != hwnd)) Remove();
        if (!_registered)
        {
            var nd = NewData(hwnd, pos);
            nd.uCallbackMessage = (uint)CallbackMessage;
            NativeMethods.SHAppBarMessage(ABM_NEW, ref nd);
            _registered = true;
            _hwnd = hwnd;
            _pos = pos;
            _lastRc = default;
        }

        var d = NewData(hwnd, pos);
        d.rc = monitor;
        NativeMethods.SHAppBarMessage(ABM_QUERYPOS, ref d);
        switch (pos)
        {
            case DockPosition.Left: d.rc.Right = d.rc.Left + thicknessPx; break;
            case DockPosition.Right: d.rc.Left = d.rc.Right - thicknessPx; break;
            case DockPosition.Top: d.rc.Bottom = d.rc.Top + thicknessPx; break;
            default: d.rc.Top = d.rc.Bottom - thicknessPx; break;
        }

        // 前回と同じなら設定し直さない(設定の変更通知が繰り返されるのを防ぐ)
        if (_reservedPx == thicknessPx && d.rc.Left == _lastRc.Left && d.rc.Top == _lastRc.Top
            && d.rc.Right == _lastRc.Right && d.rc.Bottom == _lastRc.Bottom)
            return;
        NativeMethods.SHAppBarMessage(ABM_SETPOS, ref d);
        _lastRc = d.rc;
        _reservedPx = thicknessPx;
    }

    public void Remove()
    {
        if (!_registered) return;
        var d = NewData(_hwnd, _pos);
        NativeMethods.SHAppBarMessage(ABM_REMOVE, ref d);
        _registered = false;
        _reservedPx = 0;
        _lastRc = default;
    }

    private static NativeMethods.APPBARDATA NewData(IntPtr hwnd, DockPosition pos) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NativeMethods.APPBARDATA>(),
        hWnd = hwnd,
        uEdge = EdgeOf(pos),
    };
}
