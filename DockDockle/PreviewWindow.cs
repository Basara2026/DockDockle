using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Image = System.Windows.Controls.Image;

namespace DockDockle;

/// <param name="Live">true なら DWM のライブサムネイルで表示する(false なら Thumb の静止画)</param>
internal sealed record PreviewCard(IntPtr Hwnd, string Title, ImageSource? Thumb, ImageSource Icon, bool Minimized, bool Live);

/// <summary>
/// 起動中アプリのウィンドウをサムネイルで並べるプレビュー(タスクバーのホバー表示相当)。
/// ライブ表示には DWM サムネイルを使う。DWM サムネイルは透過(レイヤード)ウィンドウには描画できないため、
/// このウィンドウは通常のウィンドウとし、背景のぼかしと角丸は DWM の機能で付ける。
/// </summary>
internal sealed class PreviewWindow : Window
{
    private const double ThumbW = 200;
    private const double ThumbH = 125;

    private readonly Border _frame = new();
    private readonly D3DMirror? _mirror;
    private readonly WrapPanel _panel = new();
    private readonly Dictionary<IntPtr, FrameworkElement> _cards = new();
    private readonly List<(IntPtr Hwnd, FrameworkElement Slot)> _liveSlots = new();
    private readonly List<IntPtr> _thumbs = new();
    private Point _tip;
    private DockPosition _pos;
    private Rect _area;
    private bool _light;
    private bool _glass;
    private bool _styled;

    public event Action<IntPtr>? ActivateRequested;
    public event Action<IntPtr>? CloseRequested;

    public PreviewWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        Background = Brushes.Transparent;

        _frame.Padding = new Thickness(6);
        _frame.Child = _panel;
        _frame.CornerRadius = new CornerRadius(8);
        Content = _frame;
        _mirror = D3DMirror.Attach(this);

        SourceInitialized += (_, _) => ApplyWindowStyle();
        IsVisibleChanged += (_, _) => { if (!IsVisible) ClearThumbs(); };
        Closed += (_, _) => ClearThumbs();
    }

    /// <summary>画面上(DIP)で占めている範囲。</summary>
    public Rect ScreenRect => new(Left, Top, Width, Height);

    private IntPtr Handle => new WindowInteropHelper(this).EnsureHandle();

    private void ApplyWindowStyle()
    {
        IntPtr h = Handle;
        long ex = NativeMethods.GetWindowLongPtr(h, NativeMethods.GWL_EXSTYLE).ToInt64();
        ex |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        NativeMethods.SetWindowLongPtr(h, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));

        // Windows 11 の角丸とアクリル背景(使えない環境では不透明な背景にする)
        int round = 2;     // DWMWCP_ROUND
        NativeMethods.DwmSetWindowAttribute(h, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        int acrylic = 3;   // DWMSBT_TRANSIENTWINDOW
        _glass = NativeMethods.DwmSetWindowAttribute(h, NativeMethods.DWMWA_SYSTEMBACKDROP_TYPE, ref acrylic, sizeof(int)) == 0;
        if (_glass)
        {
            var m = new NativeMethods.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            NativeMethods.DwmExtendFrameIntoClientArea(h, ref m);
            var src = HwndSource.FromHwnd(h);
            if (src?.CompositionTarget != null) src.CompositionTarget.BackgroundColor = Colors.Transparent;
        }
        _styled = true;
    }

    private void ApplyTheme(bool light)
    {
        _light = light;
        if (_styled)
        {
            int dark = light ? 0 : 1;
            NativeMethods.DwmSetWindowAttribute(Handle, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        }
        byte a = _glass ? (byte)0x66 : (byte)0xFF;
        var bg = new SolidColorBrush(light ? Color.FromArgb(a, 0xF3, 0xF3, 0xF3) : Color.FromArgb(a, 0x2B, 0x2B, 0x2B));
        _frame.Background = bg;
        if (!_glass) Background = bg;
    }

    /// <param name="tip">Dock のアイコンの先端(画面上の DIP 座標)。この近くにプレビューを出す</param>
    public void Open(IReadOnlyList<PreviewCard> cards, Point tip, DockPosition pos, Rect area,
                     bool light, FontFamily? font, double fontSize)
    {
        _tip = tip;
        _pos = pos;
        _area = area;
        if (!_styled) { var _ = Handle; } // ハンドルを作って装飾を適用する
        ApplyTheme(light);

        ClearThumbs();
        _panel.Children.Clear();
        _cards.Clear();
        _liveSlots.Clear();
        _panel.MaxWidth = Math.Max(240, area.Width - 40);
        foreach (var c in cards)
        {
            var e = MakeCard(c, light, font, fontSize);
            _panel.Children.Add(e);
            _cards[c.Hwnd] = e;
        }

        Reposition();
        if (!IsVisible) Show();
        ScheduleThumbs();
    }

    /// <summary>カードを 1 枚消す。残りが 0 枚なら false。</summary>
    public bool RemoveCard(IntPtr hwnd)
    {
        if (_cards.TryGetValue(hwnd, out var e))
        {
            _panel.Children.Remove(e);
            _cards.Remove(hwnd);
            _liveSlots.RemoveAll(x => x.Hwnd == hwnd);
        }
        if (_cards.Count == 0) return false;
        Reposition();
        ScheduleThumbs();
        return true;
    }

    private void Reposition()
    {
        _frame.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var sz = _frame.DesiredSize;
        double w = sz.Width, h = sz.Height;
        const double gap = 14;
        double x, y;
        switch (_pos)
        {
            case DockPosition.Left:
                x = _tip.X + gap;
                y = _tip.Y - h / 2;
                break;
            case DockPosition.Right:
                x = _tip.X - gap - w;
                y = _tip.Y - h / 2;
                break;
            case DockPosition.Top:
                x = _tip.X - w / 2;
                y = _tip.Y + gap;
                break;
            default:
                x = _tip.X - w / 2;
                y = _tip.Y - gap - h;
                break;
        }
        x = Math.Clamp(x, _area.Left + 4, Math.Max(_area.Left + 4, _area.Right - w - 4));
        y = Math.Clamp(y, _area.Top + 4, Math.Max(_area.Top + 4, _area.Bottom - h - 4));
        Width = w;
        Height = h;
        Left = x;
        Top = y;
    }

    // ---------------------------------------------------------------- DWM ライブサムネイル

    private void ScheduleThumbs() =>
        Dispatcher.InvokeAsync(UpdateThumbs, DispatcherPriority.Loaded);

    private void ClearThumbs()
    {
        foreach (var t in _thumbs) NativeMethods.DwmUnregisterThumbnail(t);
        _thumbs.Clear();
        _mirror?.SetHoles(new List<Int32Rect>());
    }

    /// <summary>各カードのサムネイル枠の位置に、ウィンドウのライブ映像を描画させる。</summary>
    private void UpdateThumbs()
    {
        ClearThumbs();
        if (!IsVisible) return;

        IntPtr dest = Handle;
        var dpi = VisualTreeHelper.GetDpi(this);
        _frame.UpdateLayout();
        var holes = new List<Int32Rect>();   // ライブ映像の上には何も描かない

        foreach (var (hwnd, slot) in _liveSlots)
        {
            try
            {
                if (slot.ActualWidth < 1 || slot.ActualHeight < 1) continue;
                var origin = slot.TransformToAncestor(_frame).Transform(new Point(0, 0));
                int bx = (int)Math.Round(origin.X * dpi.DpiScaleX);
                int by = (int)Math.Round(origin.Y * dpi.DpiScaleY);
                int bw = (int)Math.Round(slot.ActualWidth * dpi.DpiScaleX);
                int bh = (int)Math.Round(slot.ActualHeight * dpi.DpiScaleY);

                if (NativeMethods.DwmRegisterThumbnail(dest, hwnd, out var th) != 0 || th == IntPtr.Zero) continue;
                if (NativeMethods.DwmQueryThumbnailSourceSize(th, out var size) != 0 || size.cx < 40 || size.cy < 30)
                {
                    NativeMethods.DwmUnregisterThumbnail(th);
                    continue;
                }

                // 縦横比を保ったまま枠に収める(枠より小さいウィンドウは拡大しない)
                double sc = Math.Min(Math.Min((double)bw / size.cx, (double)bh / size.cy), 1.0);
                int dw = Math.Max(1, (int)(size.cx * sc)), dh = Math.Max(1, (int)(size.cy * sc));
                int dx = bx + (bw - dw) / 2, dy = by + (bh - dh) / 2;

                var props = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
                {
                    dwFlags = NativeMethods.DWM_TNP_RECTDESTINATION | NativeMethods.DWM_TNP_OPACITY
                            | NativeMethods.DWM_TNP_VISIBLE | NativeMethods.DWM_TNP_SOURCECLIENTAREAONLY,
                    rcDestination = new NativeMethods.RECT { Left = dx, Top = dy, Right = dx + dw, Bottom = dy + dh },
                    opacity = 255,
                    fVisible = 1,
                    fSourceClientAreaOnly = 0,
                };
                if (NativeMethods.DwmUpdateThumbnailProperties(th, ref props) == 0)
                {
                    _thumbs.Add(th);
                    holes.Add(new Int32Rect(dx, dy, dw, dh));
                }
                else NativeMethods.DwmUnregisterThumbnail(th);
            }
            catch
            {
            }
        }
        _mirror?.SetHoles(holes);
    }

    // ---------------------------------------------------------------- カード

    private FrameworkElement MakeCard(PreviewCard c, bool light, FontFamily? font, double fontSize)
    {
        var fg = light ? Brushes.Black : Brushes.White;
        var hoverBrush = new SolidColorBrush(light ? Color.FromArgb(0x1A, 0, 0, 0) : Color.FromArgb(0x26, 255, 255, 255));

        var icon = new Image { Source = c.Icon, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);

        var title = new TextBlock
        {
            Text = (c.Minimized ? "(最小化) " : "") + (string.IsNullOrWhiteSpace(c.Title) ? "(無題)" : c.Title),
            Foreground = fg,
            FontSize = Math.Min(fontSize, 14),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 6, 0),
        };
        if (font != null) title.FontFamily = font;

        var closeText = new TextBlock
        {
            Text = "✕",
            Foreground = fg,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var close = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(5),
            Background = Brushes.Transparent,
            Child = closeText,
            Cursor = Cursors.Hand,
        };
        close.MouseEnter += (_, _) => { close.Background = new SolidColorBrush(Color.FromRgb(0xC4, 0x2B, 0x1C)); closeText.Foreground = Brushes.White; };
        close.MouseLeave += (_, _) => { close.Background = Brushes.Transparent; closeText.Foreground = fg; };
        close.MouseLeftButtonDown += (_, e) => e.Handled = true;
        close.MouseLeftButtonUp += (_, e) => { e.Handled = true; CloseRequested?.Invoke(c.Hwnd); };

        var header = new Grid { Width = ThumbW };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(icon, 0);
        Grid.SetColumn(title, 1);
        Grid.SetColumn(close, 2);
        header.Children.Add(icon);
        header.Children.Add(title);
        header.Children.Add(close);

        // サムネイル枠。ライブ表示のときは、この枠の位置に DWM がウィンドウの映像を重ねて描く。
        // 取得できなかった場合に備えて、静止画かアプリのアイコンを下に置いておく
        FrameworkElement thumbContent;
        if (c.Thumb != null)
        {
            var img = new Image { Source = c.Thumb, Stretch = Stretch.Uniform, MaxWidth = ThumbW, MaxHeight = ThumbH };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            thumbContent = img;
        }
        else
        {
            var big = new Image { Source = c.Icon, Width = 56, Height = 56 };
            RenderOptions.SetBitmapScalingMode(big, BitmapScalingMode.HighQuality);
            thumbContent = big;
        }
        var thumbBox = new Border
        {
            Width = ThumbW,
            Height = ThumbH,
            Margin = new Thickness(0, 6, 0, 0),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(light ? Color.FromArgb(0x14, 0, 0, 0) : Color.FromArgb(0x30, 0, 0, 0)),
            ClipToBounds = true,
            Child = thumbContent,
        };
        if (c.Live) _liveSlots.Add((c.Hwnd, thumbBox));

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(thumbBox);

        var card = new Border
        {
            Padding = new Thickness(8),
            Margin = new Thickness(3),
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            Child = stack,
            Cursor = Cursors.Hand,
        };
        card.MouseEnter += (_, _) => card.Background = hoverBrush;
        card.MouseLeave += (_, _) => card.Background = Brushes.Transparent;
        card.MouseLeftButtonDown += (_, e) => e.Handled = true;
        card.MouseLeftButtonUp += (_, e) => { e.Handled = true; ActivateRequested?.Invoke(c.Hwnd); };
        return card;
    }
}
