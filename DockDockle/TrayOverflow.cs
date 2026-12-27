using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DockDockle;

internal enum TrayButton { Down, Up, Right }

/// <summary>ファン・グリッド・リスト表示に並べる、非表示のトレイアイコン 1 つ分。</summary>
internal sealed record TrayEntry(string Name, string Key, ImageSource Icon);

/// <summary>
/// ファン・グリッド・リスト表示の中のクリックを、トレイアイコンの持ち主へ送る。
/// ダブルクリックを受けられるよう、左クリックではダブルクリックの時間が過ぎてから表示を閉じる。
/// </summary>
internal sealed class TrayClicker
{
    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    private readonly TrayIconService _service;
    private readonly Action _dismiss;
    private readonly DispatcherTimer _close;
    private string _lastKey = "";
    private DateTime _lastDown = DateTime.MinValue;
    private bool _double;

    public TrayClicker(TrayIconService service, Action dismiss)
    {
        _service = service;
        _dismiss = dismiss;
        _close = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(GetDoubleClickTime()) };
        _close.Tick += (_, _) => { _close.Stop(); _dismiss(); };
    }

    public void Cancel() => _close.Stop();

    public void Button(string key, TrayButton button)
    {
        if (_service.Find(key) is not { } icon) return;
        switch (button)
        {
            case TrayButton.Down:
                _close.Stop();
                var now = DateTime.UtcNow;
                _double = key == _lastKey && (now - _lastDown).TotalMilliseconds <= GetDoubleClickTime();
                _lastKey = key;
                _lastDown = _double ? DateTime.MinValue : now;
                _service.LeftDown(icon, _double);
                break;
            case TrayButton.Up:
                _service.LeftUp(icon);
                if (_double) _dismiss();
                else _close.Start();
                break;
            default:
                // メニューの邪魔にならないよう、先に表示を閉じる
                _close.Stop();
                _dismiss();
                _service.RightClick(icon);
                break;
        }
    }
}

internal static class TrayImages
{
    /// <summary>小さいトレイの画像がぼけて見えにくいよう、余白を付けて少し小さく置く。</summary>
    public static ImageSource Pad(ImageSource icon)
    {
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var dc = visual.RenderOpen()) dc.DrawImage(icon, new Rect(24, 24, 80, 80));
        return Render(visual);
    }

    private static ImageSource? _overflowIcon;

    /// <summary>
    /// 非表示のアイコンをまとめた項目の画像(Assets/SystemTray.png)。Dock の位置に合わせて回転する
    /// (下: そのまま、左: 時計回りに 90°、右: 反時計回りに 90°、上: 180°)。
    /// </summary>
    public static ImageSource Overflow(DockPosition pos)
    {
        if (_overflowIcon == null)
        {
            var bmp = new BitmapImage(new Uri("pack://application:,,,/Assets/SystemTray.png", UriKind.Absolute));
            bmp.Freeze();
            _overflowIcon = bmp;
        }
        double angle = pos switch { DockPosition.Left => 90, DockPosition.Right => 270, DockPosition.Top => 180, _ => 0 };
        if (angle == 0) return _overflowIcon;
        var rotated = new TransformedBitmap((BitmapSource)_overflowIcon, new RotateTransform(angle));
        rotated.Freeze();
        return rotated;
    }

    private static ImageSource Render(DrawingVisual visual)
    {
        var bmp = new RenderTargetBitmap(128, 128, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        bmp.Freeze();
        return bmp;
    }
}
