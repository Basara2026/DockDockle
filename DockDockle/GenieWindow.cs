using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Image = System.Windows.Controls.Image;

namespace DockDockle;

/// <summary>
/// 最小化・復元アニメーション用の透明な全画面オーバーレイ。
/// ウィンドウの画像を細い帯に分け、Dock 側の帯から順に Dock のアイコンへ吸い込ませる(ジーニー効果風)。
/// </summary>
internal sealed class GenieWindow : Window, IGenieRenderer
{
    private const int N = 40;
    private const double Delay = 0.45;

    private readonly Canvas _canvas = new();
    private readonly Image[] _strips = new Image[N];
    private readonly Stopwatch _sw = new();
    private bool _active;
    private bool _reverse;
    private double _ms;
    private Rect _from;
    private Func<Point> _target = () => new Point();
    private DockPosition _pos;
    private Action? _done;
    private DispatcherTimer? _hideTimer;

    public GenieWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = null;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        IsHitTestVisible = false;
        Left = 0;
        Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;
        Content = _canvas;

        for (int i = 0; i < N; i++)
        {
            var img = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            _strips[i] = img;
            _canvas.Children.Add(img);
        }

        SourceInitialized += (_, _) =>
        {
            IntPtr h = new WindowInteropHelper(this).Handle;
            long ex = NativeMethods.GetWindowLongPtr(h, NativeMethods.GWL_EXSTYLE).ToInt64();
            ex |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TRANSPARENT;
            NativeMethods.SetWindowLongPtr(h, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));
        };
    }

    public bool IsPlaying => _active;

    /// <param name="from">ウィンドウの範囲(DIP、画面座標)</param>
    /// <param name="target">Dock のアイコン中心(DIP、画面座標)。毎フレーム取得する</param>
    /// <param name="reverse">true で Dock からウィンドウへ広がる(復元)</param>
    private void BuildStrips(BitmapSource snap, DockPosition pos)
    {
        int pw = snap.PixelWidth, ph = snap.PixelHeight;
        bool hBands = pos is DockPosition.Bottom or DockPosition.Top;
        for (int i = 0; i < N; i++)
        {
            Int32Rect r;
            if (hBands)
            {
                int y0 = i * ph / N, y1 = (i + 1) * ph / N;
                r = new Int32Rect(0, y0, pw, Math.Max(1, y1 - y0));
            }
            else
            {
                int x0 = i * pw / N, x1 = (i + 1) * pw / N;
                r = new Int32Rect(x0, 0, Math.Max(1, x1 - x0), ph);
            }
            _strips[i].Source = new CroppedBitmap(snap, r);
        }
    }

    public bool Play(BitmapSource snap, Rect from, Func<Point> target, DockPosition pos, bool reverse, double ms, Action? done)
    {
        if (_active) return false;
        _hideTimer?.Stop();

        _from = from;
        _target = target;
        _pos = pos;
        _reverse = reverse;
        _ms = Math.Max(50, ms);
        _done = done;

        BuildStrips(snap, pos);

        Apply(reverse ? 1 : 0);
        Show();
        _active = true;
        _sw.Restart();
        CompositionTarget.Rendering += OnRender;
        return true;
    }

    private void OnRender(object? sender, EventArgs e)
    {
        double p = Math.Min(1, _sw.Elapsed.TotalMilliseconds / _ms);
        Apply(_reverse ? 1 - p : p);
        if (p < 1) return;

        CompositionTarget.Rendering -= OnRender;
        _active = false;
        var done = _done;
        _done = null;
        if (_reverse)
        {
            // 実ウィンドウが表示されてから少し待って消す(ちらつき防止)
            done?.Invoke();
            _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _hideTimer.Tick += (_, _) => { _hideTimer?.Stop(); if (!_active) Hide(); };
            _hideTimer.Start();
        }
        else
        {
            Hide();
            done?.Invoke();
        }
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
    private static double Smooth(double x) => x * x * (3 - 2 * x);

    private void Apply(double q)
    {
        Point t = _target();
        double W = _from.Width, H = _from.Height;
        bool hBands = _pos is DockPosition.Bottom or DockPosition.Top;

        _canvas.Opacity = q > 0.85 ? Math.Clamp((1 - q) / 0.15, 0, 1) : 1;

        for (int i = 0; i < N; i++)
        {
            double f = (i + 0.5) / N;
            // Dock に近い側の帯ほど先に動き出す
            double near = _pos is DockPosition.Left or DockPosition.Top ? 1 - f : f;
            double s = Smooth(Math.Clamp((q - (1 - near) * Delay) / (1 - Delay), 0, 1));
            double squeeze = Lerp(1, 0.04, s * s);
            double thin = Lerp(1, 0.35, s);

            double cx, cy, w, h;
            if (hBands)
            {
                cx = Lerp(_from.X + W / 2, t.X, s);
                cy = Lerp(_from.Y + H * f, t.Y, s);
                w = W * squeeze;
                h = H / N * thin + 1.5;
            }
            else
            {
                cx = Lerp(_from.X + W * f, t.X, s);
                cy = Lerp(_from.Y + H / 2, t.Y, s);
                w = W / N * thin + 1.5;
                h = H * squeeze;
            }
            var img = _strips[i];
            img.Width = Math.Max(0.5, w);
            img.Height = Math.Max(0.5, h);
            Canvas.SetLeft(img, cx - w / 2);
            Canvas.SetTop(img, cy - h / 2);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        CompositionTarget.Rendering -= OnRender;
        base.OnClosed(e);
    }
}
