using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Ellipse = System.Windows.Shapes.Ellipse;
using Rectangle = System.Windows.Shapes.Rectangle;
using Image = System.Windows.Controls.Image;

namespace DockDockle;

public partial class MainWindow : Window
{
    private const double Gap = 6;
    private const double SepExtra = 16;   // 区切り線の分の追加の間隔
    private const double PadH = 12;
    private const double TopPad = 8;
    private const double BottomPad = 14;
    private const double LabelH = 34;
    private const double LabelReserveW = 240;

    private static AppSettings S => App.Settings;
    private static DockPosition Pos => S.Position;
    private static bool Vertical => S.Position is DockPosition.Left or DockPosition.Right;

    // ウィンドウ座標 → Dock の軸(along: 並ぶ方向の位置 / depth: 画面端からの距離)
    private double AlongOf(Point p) => Vertical ? p.Y : p.X;
    private double DepthOf(Point p) => Pos switch
    {
        DockPosition.Left => p.X,
        DockPosition.Right => _thick - p.X,
        DockPosition.Top => p.Y,
        _ => _thick - p.Y,
    };

    private readonly List<DockItemView> _pinnedViews = new();
    private readonly List<DockItemView> _runningViews = new();
    private readonly List<DockItemView> _recentViews = new();   // 最近使った登録外のアプリ
    private readonly Dictionary<string, bool> _recentExists = new(StringComparer.OrdinalIgnoreCase);
    private IntPtr _lastRecordedForeground;
    private const int MaxRecentShown = 3;
    private readonly List<DockItemView> _minViews = new();
    private DockItemView? _binView;   // ごみ箱(いちばん端)
    private List<DockItemView> _items = new();   // 表示順(登録項目 → 起動中 → 最小化)
    private readonly Border[] _seps = { new Border(), new Border(), new Border() };
    private readonly Border _dropHint = new();
    private DockItemView? _dropTarget;
    private readonly DispatcherTimer _timer;
    private IntPtr _hwnd;

    private double _len, _thick, _barH, _barLen, _barStart;
    private double _labelReserve = LabelReserveW;
    private FanWindow? _fan;
    private FolderPopupWindow? _popup;
    /// <summary>ファン表示、またはグリッド・リスト表示が開いているか</summary>
    private bool FolderPopupOpen => (_fan?.IsOpen ?? false) || (_popup?.IsOpen ?? false);
    private DockItemView? _fanFor;

    // サムネイルプレビュー
    private PreviewWindow? _preview;
    private DockItemView? _previewFor;
    private DockItemView? _hoverView;
    private DateTime _hoverSince = DateTime.MaxValue;
    private DateTime _previewOutside = DateTime.MaxValue;
    private Rect _previewZone;   // プレビューとアイコンを含む範囲(DIP、画面座標)
    private double _hideProgress;
    private bool _autoHidden;
    private DateTime _outsideSince = DateTime.MaxValue;
    private DateTime _forceShowUntil = DateTime.MinValue;
    private bool _menuOpen;
    private bool _fullscreenHidden;
    private DateTime _lastRunningCheck = DateTime.MinValue;
    private DateTime _lastFsCheck = DateTime.MinValue;
    private DateTime _lastTrack = DateTime.MinValue;
    private bool _checking;
    private int _hoverIndex = -1;
    private bool _dirty = true;
    private double _lastAlong = double.NaN;

    private Brush _dotBrush = Brushes.Gray;

    // ユーザー指定の PNG 画像による見た目(未指定は null)
    private readonly Rectangle[] _bgPieces = { new Rectangle(), new Rectangle(), new Rectangle() };
    private BitmapSource? _bgImage;      // 背景(縦の Dock では回転済み)
    private BitmapSource? _sepImage;     // 区切り線(縦の Dock では回転済み)
    private double _sepAlongRatio = 1;   // 区切り線の「並び方向の長さ ÷ Dock の太さ」
    private BitmapSource? _dotImage;     // 起動中の点
    private double _dotW = 4, _dotH = 4;

    // ウィンドウ追跡・最小化アニメーション
    private List<WinInfo>? _lastInfos;
    private readonly Dictionary<IntPtr, WindowSnapshot> _snaps = new();
    private readonly Dictionary<IntPtr, DateTime> _lastAttempt = new();
    private readonly HashSet<IntPtr> _animating = new();
    private GlobalMinimizeHook? _minHook;                                   // 最小化の直前に通知を受けるフック
    private readonly Dictionary<IntPtr, DateTime> _hookHandled = new();     // フックで先に処理したウィンドウ(後から来る MINIMIZESTART を無視する)
    private bool _capturing;
    private IGenieRenderer? _genie;
    private IntPtr _winEventHook;
    private readonly NativeMethods.WinEventDelegate _winEventProc;

    // ドラッグ
    private DockItemView? _pressed;
    private Point _pressPoint;
    private Point _dragPoint;
    private bool _dragging;
    private bool _willRemove;
    private int _dragInsertIndex;

    public MainWindow()
    {
        InitializeComponent();
        _winEventProc = OnWinEvent;

        // 背景画像(3 分割)は Bar の直後 = 項目や区切り線よりも後ろ
        for (int i = 0; i < _bgPieces.Length; i++)
        {
            var piece = _bgPieces[i];
            piece.IsHitTestVisible = false;
            piece.Visibility = Visibility.Collapsed;
            RenderOptions.SetEdgeMode(piece, EdgeMode.Aliased);   // つなぎ目に隙間・重なりを出さない
            RenderOptions.SetBitmapScalingMode(piece, BitmapScalingMode.HighQuality);
            Root.Children.Insert(1 + i, piece);
        }

        foreach (var sep in _seps)
        {
            sep.IsHitTestVisible = false;
            sep.Visibility = Visibility.Collapsed;
            Root.Children.Add(sep);
        }

        _dropHint.IsHitTestVisible = false;
        _dropHint.Visibility = Visibility.Collapsed;
        _dropHint.CornerRadius = new CornerRadius(10);
        _dropHint.BorderThickness = new Thickness(1.5);
        Root.Children.Add(_dropHint);

        // 見た目は Direct3D 11 + DirectComposition で描く(WPF の要素はレイアウトと入力だけに使う)
        D3DMirror.Attach(this);

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += OnTick;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            long ex = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            ex |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
            NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));
            System.Windows.Interop.HwndSource.FromHwnd(_hwnd)?.AddHook(AppBarWndProc);
        };
        Loaded += (_, _) =>
        {
            UpdateTheme();
            ApplySettings();
            _winEventHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_MINIMIZESTART, NativeMethods.EVENT_SYSTEM_MINIMIZESTART,
                IntPtr.Zero, _winEventProc, 0, 0, 0 /* WINEVENT_OUTOFCONTEXT */);
            _timer.Start();

            // 最小化の瞬間に時間がかからないよう、アニメーションの描画役を先に作っておく
            Dispatcher.InvokeAsync(() => { _ = Genie; }, DispatcherPriority.ApplicationIdle);
            // 初めてのファン表示でだけ遅くならないよう、手の空いたときに準備運動をしておく
            Dispatcher.InvokeAsync(FanWindow.WarmUp, DispatcherPriority.ApplicationIdle);
            // ファン表示のウィンドウも、先に作って画面の外で待機させておく
            Dispatcher.InvokeAsync(PrepareFan, DispatcherPriority.ApplicationIdle);
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            _appBar.Remove();
            if (_winEventHook != IntPtr.Zero) NativeMethods.UnhookWinEvent(_winEventHook);
            _minHook?.Dispose();
            _minHook = null;
            StopTrayService();
            TaskbarHider.Restore();
            _genie?.Close();
            try { if (_fan?.IsUsable == true) _fan.Close(); } catch { }
            try { if (_popup != null) { _popup.Dismissed -= OnFanDismissed; _popup.Close(); } } catch { }
            FanWindow.ShutdownRenderer();
            _preview?.Close();
            _relayoutTimer.Stop();
            SystemEvents.DisplaySettingsChanged -= OnSystemChanged;
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
        };
        _relayoutTimer.Tick += OnRelayoutTick;
        DpiChanged += (_, _) => ScheduleRelayout();
        SystemEvents.DisplaySettingsChanged += OnSystemChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    // ------------------------------------------------------------ 設定反映

    public void ApplySettings()
    {
        _fan?.Dismiss();
        _popup?.Dismiss();
        ClosePreview();
        if (_genie != null && !_genie.IsPlaying)
        {
            _genie.Close();
            _genie = null;
            Dispatcher.InvokeAsync(() => { _ = Genie; }, DispatcherPriority.ApplicationIdle);
        }
        UpdateLabelFont();
        UpdateTheme();   // 見た目の画像(背景・区切り線・点)の変更も、ここで反映する
        UpdateMinimizeHook();
        UpdateTrayService();
        TaskbarHider.Apply(S.HideTaskbar);
        ApplyMetrics();
        RebuildItems();
    }

    private void ApplyMetrics()
    {
        double size = S.IconSize;
        _barH = size + TopPad + BottomPad;
        double extra = size * (S.MaxScale - 1);
        _labelReserve = Math.Max(LabelReserveW, S.LabelFontSize * 16);
        double labelSpace = Vertical ? _labelReserve : Math.Max(LabelH, S.LabelFontSize * 1.5 + 24);
        if (S.ShowTrayIcons)
        {
            // ツールチップの全文が切れないよう、数行分の場所を確保する
            _labelReserve = Math.Max(_labelReserve, S.TrayTipFontSize * 18);
            labelSpace = Vertical ? _labelReserve : Math.Max(labelSpace, S.TrayTipFontSize * 1.5 * 7 + 24);
        }
        _thick = Math.Ceiling(_barH + extra + labelSpace + S.BottomMargin + 6);
        UpdateAppBar();   // 先に作業領域を確保してから、Dock の位置を決める
        var wa = GetWorkAreaDip(out _);
        switch (Pos)
        {
            case DockPosition.Left:
                _len = wa.Height;
                Left = wa.Left; Top = wa.Top; Width = _thick; Height = _len;
                break;
            case DockPosition.Right:
                _len = wa.Height;
                Left = wa.Right - _thick; Top = wa.Top; Width = _thick; Height = _len;
                break;
            case DockPosition.Top:
                _len = wa.Width;
                Left = wa.Left; Top = wa.Top; Width = _len; Height = _thick;
                break;
            default:
                _len = wa.Width;
                Left = wa.Left; Top = wa.Bottom - _thick; Width = _len; Height = _thick;
                break;
        }
        _dirty = true;
    }

    // ---------------------------------------------------------------- ウィンドウを Dock に重ねない

    private readonly AppBarHelper _appBar = new();
    private DateTime _appBarSetAt = DateTime.MinValue;

    /// <summary>
    /// 「自動的に隠す」がオフで「重ならないようにする」がオンのとき、Dock の見える部分(バー+余白)の分だけ
    /// 画面の端を作業領域から外す(アプリバー登録)。他のウィンドウの最大化などは、この内側に収まる。
    /// </summary>
    private void UpdateAppBar()
    {
        if (_hwnd == IntPtr.Zero) return;
        try
        {
            if (S.AutoHide || !S.AvoidWindowOverlap) { _appBar.Remove(); return; }
            IntPtr mon = NativeMethods.MonitorFromPoint(new NativeMethods.POINT { X = 0, Y = 0 }, NativeMethods.MONITOR_DEFAULTTOPRIMARY);
            var mi = new NativeMethods.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (mon == IntPtr.Zero || !NativeMethods.GetMonitorInfo(mon, ref mi)) return;
            var d = VisualTreeHelper.GetDpi(this);
            double dip = _barH + S.BottomMargin;
            int px = (int)Math.Ceiling(dip * (Vertical ? d.DpiScaleX : d.DpiScaleY));
            _appBar.Update(_hwnd, Pos, px, mi.rcMonitor);
            _appBarSetAt = DateTime.UtcNow;
        }
        catch
        {
        }
    }

    private IntPtr AppBarWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == AppBarHelper.CallbackMessage || msg == _taskbarCreatedMsg)
        {
            if (msg == _taskbarCreatedMsg) _appBar.ForgetRegistration();   // エクスプローラーの再起動で登録が消えるので、取り直す
            // 自分の変更で来た通知は無視する(無限に繰り返さないため)
            if ((DateTime.UtcNow - _appBarSetAt).TotalMilliseconds > 500 || msg == _taskbarCreatedMsg)
                Dispatcher.InvokeAsync(DoRelayout);
        }
        return IntPtr.Zero;
    }

    private readonly int _taskbarCreatedMsg = (int)NativeMethods.RegisterWindowMessage("TaskbarCreated");

    // ---------------------------------------------------------------- 画面構成の変化への追従

    /// <summary>
    /// プライマリモニターの作業領域(DIP)と、ピクセル単位の矩形。
    /// WPF の SystemParameters.WorkArea はキャッシュされており、ディスプレイの接続・電源の変化の直後は古い値になることがあるため、
    /// Windows から直接取得する。
    /// </summary>
    private Rect GetWorkAreaDip(out NativeMethods.RECT px)
    {
        px = default;
        try
        {
            IntPtr mon = NativeMethods.MonitorFromPoint(new NativeMethods.POINT { X = 0, Y = 0 }, NativeMethods.MONITOR_DEFAULTTOPRIMARY);
            var mi = new NativeMethods.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (mon != IntPtr.Zero && NativeMethods.GetMonitorInfo(mon, ref mi)
                && mi.rcWork.Right > mi.rcWork.Left && mi.rcWork.Bottom > mi.rcWork.Top)
            {
                px = mi.rcWork;
                _appBar.AddBack(ref px);   // 自分が確保した分は、Dock の位置を決めるときは作業領域に含める
                var d = VisualTreeHelper.GetDpi(this);
                return new Rect(px.Left / d.DpiScaleX, px.Top / d.DpiScaleY,
                                (px.Right - px.Left) / d.DpiScaleX, (px.Bottom - px.Top) / d.DpiScaleY);
            }
        }
        catch
        {
        }
        return SystemParameters.WorkArea;
    }

    private static readonly int[] RelayoutDelaysMs = { 500, 1500, 4000, 10000 };
    private readonly DispatcherTimer _relayoutTimer = new();
    private int _relayoutStep;
    private DateTime _lastWatch = DateTime.MinValue;

    /// <summary>画面構成が変わったとき(ディスプレイの電源・解像度、スリープ復帰など)に、Dock の位置を取り直す。
    /// 変化の直後は値が落ち着いていないことがあるので、少し間を置いて何度か繰り返す。</summary>
    private void ScheduleRelayout()
    {
        Dispatcher.InvokeAsync(() =>
        {
            DoRelayout();
            _relayoutStep = 0;
            _relayoutTimer.Stop();
            _relayoutTimer.Interval = TimeSpan.FromMilliseconds(RelayoutDelaysMs[0]);
            _relayoutTimer.Start();
        });
    }

    private void OnRelayoutTick(object? sender, EventArgs e)
    {
        _relayoutTimer.Stop();
        DoRelayout();
        _relayoutStep++;
        if (_relayoutStep < RelayoutDelaysMs.Length)
        {
            _relayoutTimer.Interval = TimeSpan.FromMilliseconds(RelayoutDelaysMs[_relayoutStep]);
            _relayoutTimer.Start();
        }
    }

    private void DoRelayout()
    {
        UpdateTheme();
        // アニメーション用の Direct3D 面は画面サイズで作るので、再生中でなければ作り直す
        if (_genie != null && !_genie.IsPlaying)
        {
            _genie.Close();
            _genie = null;
            Dispatcher.InvokeAsync(() => { _ = Genie; }, DispatcherPriority.ApplicationIdle);
        }
        ApplyMetrics();
        if (!_fullscreenHidden && !IsVisible) Show();
        if (_hwnd != IntPtr.Zero)
            NativeMethods.SetWindowPos(_hwnd, new IntPtr(-1), 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    /// <summary>念のための見張り: Dock のウィンドウが作業領域の端に収まっていなければ位置を取り直す。</summary>
    private void CheckPlacement()
    {
        if (_hwnd == IntPtr.Zero) return;
        GetWorkAreaDip(out var rc);
        if (rc.Right <= rc.Left || !NativeMethods.GetWindowRect(_hwnd, out var wr)) return;

        static bool Near(int a, int b) => Math.Abs(a - b) <= 3;
        bool ok = Pos switch
        {
            DockPosition.Left => Near(wr.Left, rc.Left) && Near(wr.Top, rc.Top) && Near(wr.Bottom, rc.Bottom),
            DockPosition.Right => Near(wr.Right, rc.Right) && Near(wr.Top, rc.Top) && Near(wr.Bottom, rc.Bottom),
            DockPosition.Top => Near(wr.Left, rc.Left) && Near(wr.Right, rc.Right) && Near(wr.Top, rc.Top),
            _ => Near(wr.Left, rc.Left) && Near(wr.Right, rc.Right) && Near(wr.Bottom, rc.Bottom),
        };
        if (!ok || (!_fullscreenHidden && !NativeMethods.IsWindowVisible(_hwnd))) DoRelayout();
    }

    private void OnSystemChanged(object? sender, EventArgs e) => ScheduleRelayout();

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) ScheduleRelayout();
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect
            or SessionSwitchReason.RemoteConnect or SessionSwitchReason.SessionLogon)
            ScheduleRelayout();
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) =>
        Dispatcher.InvokeAsync(DoRelayout);

    private void UpdateTheme()
    {
        bool light = ThemeHelper.IsLight();
        Bar.Background = new SolidColorBrush(light ? Color.FromArgb(0xB8, 0xF3, 0xF3, 0xF3) : Color.FromArgb(0xB8, 0x2B, 0x2B, 0x2B));
        Bar.BorderBrush = new SolidColorBrush(light ? Color.FromArgb(0x30, 0, 0, 0) : Color.FromArgb(0x30, 255, 255, 255));
        HoverLabel.Background = new SolidColorBrush(light ? Color.FromArgb(0xEE, 0xF9, 0xF9, 0xF9) : Color.FromArgb(0xEE, 0x2B, 0x2B, 0x2B));
        HoverLabel.BorderBrush = Bar.BorderBrush;
        HoverLabelText.Foreground = light ? Brushes.Black : Brushes.White;
        EmptyHint.Foreground = light ? Brushes.DimGray : Brushes.Silver;
        _dotBrush = light ? new SolidColorBrush(Color.FromRgb(0x40, 0x40, 0x40)) : new SolidColorBrush(Color.FromRgb(0xE0, 0xE0, 0xE0));
        var sepBrush = new SolidColorBrush(light ? Color.FromArgb(0x50, 0, 0, 0) : Color.FromArgb(0x60, 255, 255, 255));
        foreach (var sep in _seps) sep.Background = sepBrush;
        UpdateCustomVisuals(light);
        _dropHint.Background = new SolidColorBrush(Color.FromArgb(0x4D, 0x3B, 0x82, 0xF6));
        _dropHint.BorderBrush = new SolidColorBrush(Color.FromArgb(0xCC, 0x3B, 0x82, 0xF6));
        foreach (var v in _items) v.Dot.Fill = _dotBrush;
        _dirty = true;
    }

    /// <summary>
    /// ユーザー指定の PNG 画像(背景・区切り線・起動中の点)があれば、標準の見た目の代わりに使う。
    /// 縦の Dock(左・右)では背景と区切り線の画像を 90 度回転する。
    /// </summary>
    private void UpdateCustomVisuals(bool light)
    {
        // 背景: 画像を左・中央・右(縦のときは上・中央・下)の 3 つに分ける
        var bg = CustomImages.Load(light ? S.BackgroundImageLight : S.BackgroundImageDark);
        if (bg != null && Vertical) bg = CustomImages.Rotate90(bg);
        _bgImage = bg;
        if (bg != null)
        {
            Bar.Background = Brushes.Transparent;   // 右クリックなどの当たり判定は残す
            Bar.BorderBrush = null;
            for (int i = 0; i < _bgPieces.Length; i++)
            {
                var br = new ImageBrush(bg)
                {
                    Stretch = Stretch.Fill,
                    ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
                    Viewbox = Vertical ? new Rect(0, i / 3.0, 1, 1 / 3.0) : new Rect(i / 3.0, 0, 1 / 3.0, 1),
                };
                br.Freeze();
                _bgPieces[i].Fill = br;
            }
        }
        else
        {
            foreach (var piece in _bgPieces) piece.Visibility = Visibility.Collapsed;
        }

        // 区切り線
        var sp = CustomImages.Load(light ? S.SeparatorImageLight : S.SeparatorImageDark);
        if (sp != null && Vertical) sp = CustomImages.Rotate90(sp);
        _sepImage = sp;
        if (sp != null)
        {
            double along = Vertical ? sp.Height : sp.Width;
            double across = Vertical ? sp.Width : sp.Height;
            _sepAlongRatio = across > 0 ? along / across : 1;
            var sb = new ImageBrush(sp) { Stretch = Stretch.Fill };
            sb.Freeze();
            foreach (var sep in _seps) sep.Background = sb;
        }

        // 起動中の点
        var dm = CustomImages.Load(S.DotImage);
        if (dm != null)
        {
            // ドットの画像は、Dock の位置に合わせて回す(下: そのまま / 左: 時計回りに 90° / 右: 反時計回りに 90° / 上: 180°)
            int dotAngle = S.Position switch
            {
                DockPosition.Left => 90,
                DockPosition.Right => 270,
                DockPosition.Top => 180,
                _ => 0,
            };
            dm = CustomImages.Rotate(dm, dotAngle);
        }
        _dotImage = dm;
        if (dm != null)
        {
            _dotW = Math.Clamp(dm.Width, 1, 64);
            _dotH = Math.Clamp(dm.Height, 1, 64);
            var db = new ImageBrush(dm) { Stretch = Stretch.Fill };
            db.Freeze();
            _dotBrush = db;
        }
        else
        {
            _dotW = _dotH = 4;
        }
    }

    /// <summary>背景画像を Bar の位置・大きさに合わせて置く。両端はそのままの比率で、中央だけを伸縮させる。</summary>
    private void PlaceBackground(double bx, double by, double bw, double bh)
    {
        if (_bgImage == null) return;
        double iw = _bgImage.Width, ih = _bgImage.Height;
        if (iw <= 0 || ih <= 0 || bw <= 0 || bh <= 0)
        {
            foreach (var piece in _bgPieces) piece.Visibility = Visibility.Collapsed;
            return;
        }

        double across = Vertical ? bw : bh;     // Dock の太さ
        double length = Vertical ? bh : bw;     // Dock の長さ
        double alongPx = Vertical ? ih : iw;
        double acrossPx = Vertical ? iw : ih;
        double scale = across / acrossPx;       // 画像の太さ方向を Dock の太さに合わせる
        double cap = Math.Min(alongPx / 3 * scale, length / 2);
        double mid = Math.Max(0, length - cap * 2);

        double[] size = { cap, mid, cap };
        double pos = 0;
        for (int i = 0; i < _bgPieces.Length; i++)
        {
            var piece = _bgPieces[i];
            if (Vertical)
            {
                piece.Width = bw;
                piece.Height = size[i];
                Canvas.SetLeft(piece, bx);
                Canvas.SetTop(piece, by + pos);
            }
            else
            {
                piece.Width = size[i];
                piece.Height = bh;
                Canvas.SetLeft(piece, bx + pos);
                Canvas.SetTop(piece, by);
            }
            piece.Visibility = Visibility.Visible;
            pos += size[i];
        }
    }

    // ------------------------------------------------------------ 項目の構築

    /// <summary>
    /// 表示順: 登録アプリ → (区切り線) → 登録していないアプリ(起動中 → 最近使った)
    ///       → (区切り線) → 登録フォルダー → 登録ファイル → 最小化 → ごみ箱。
    /// dragged を指定すると、ドラッグ中の項目を同じ種類の中の dragIndex 番目に入れた並びにする。
    /// </summary>
    private List<DockItemView> BuildOrder(DockItemView? dragged = null, int dragIndex = 0)
    {
        var pinned = _pinnedViews.ToList();
        if (dragged != null && pinned.Remove(dragged))
        {
            var same = pinned.Where(o => o.PinGroup == dragged.PinGroup).ToList();
            int at = Math.Clamp(dragIndex, 0, same.Count);
            int pos = at < same.Count ? pinned.IndexOf(same[at])
                    : same.Count > 0 ? pinned.IndexOf(same[^1]) + 1
                    : pinned.Count;
            pinned.Insert(pos, dragged);
        }

        var list = new List<DockItemView>(pinned.Count + _runningViews.Count + _recentViews.Count + _minViews.Count + 1);
        list.AddRange(pinned.Where(v => v.PinGroup == 0));
        list.AddRange(_runningViews);
        list.AddRange(_recentViews);
        list.AddRange(pinned.Where(v => v.PinGroup == 1));
        list.AddRange(pinned.Where(v => v.PinGroup == 2));
        list.AddRange(_minViews);
        list.AddRange(_trayViews);
        if (_overflowView != null) list.Add(_overflowView);
        if (_binView != null)
        {
            _binView.AfterTray = _trayViews.Count > 0 || _overflowView != null;
            list.Add(_binView);
        }
        return list;
    }

    private void Recompose()
    {
        _items = BuildOrder();
        _hoverIndex = -1;
        _dirty = true;
    }

    private void RebuildItems()
    {
        foreach (var v in _items) Root.Children.Remove(v.Element);
        _pinnedViews.Clear();
        _runningViews.Clear();
        _recentViews.Clear();
        _recentExists.Clear();
        _minViews.Clear();
        _trayViews.Clear();
        _overflowView = null;
        _lastTraySync = DateTime.MinValue;
        _binView = null;
        S.EnsureBinLast();
        foreach (var s in S.Items)
        {
            if (RecycleBinHelper.IsRecycleBin(s.Path))
            {
                if (_binView == null) _binView = CreateView(s); // 重複して登録されていても 1 つだけ表示する
            }
            else
            {
                _pinnedViews.Add(CreateView(s));
            }
        }
        Recompose();
        Layout();
        _lastRunningCheck = DateTime.MinValue;
        if (_lastInfos != null) ApplyWindowInfos(_lastInfos);
    }

    /// <summary>アプリとして扱う対象か(.exe など実行できるもの、ショートカット、ストアアプリ)。</summary>
    private static bool IsAppTarget(string target)
    {
        if (target.StartsWith(@"shell:appsfolder\", StringComparison.OrdinalIgnoreCase)) return true;
        string ext = Path.GetExtension(target);
        return ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase)   // 解決できなかったショートカット
            || ext.Equals(".com", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".appref-ms", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>登録するパスの種類(0 = アプリ、1 = フォルダー、2 = ファイル)。CreateView と同じ判定。</summary>
    private static int PinGroupOfPath(string path)
    {
        string target = path;
        if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
            && ShellHelper.TryResolveShortcut(path, out var t) && !string.IsNullOrEmpty(t))
            target = t;
        if (Directory.Exists(target)) return 1;
        return IsAppTarget(target) ? 0 : 2;
    }

    private DockItemView CreateView(DockItemSetting s)
    {
        var v = new DockItemView
        {
            Setting = s,
            Kind = RecycleBinHelper.IsRecycleBin(s.Path) ? DockItemKind.RecycleBin : DockItemKind.Pinned,
        };

        string target = s.Path;
        if (s.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
            && ShellHelper.TryResolveShortcut(s.Path, out var t) && !string.IsNullOrEmpty(t))
            target = t;
        v.ExePath = target;
        v.IsExe = target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        v.AppKey = WindowTracker.KeyForPath(target);
        string iconPath = (File.Exists(target) || Directory.Exists(target)) ? target : s.Path;

        v.IsFolder = Directory.Exists(target);
        v.IsApp = !v.IsFolder && IsAppTarget(target);
        v.FolderPath = target;

        if (RecycleBinHelper.IsRecycleBin(s.Path))
        {
            v.IsRecycleBin = true;
            v.BinFull = RecycleBinHelper.GetItemCount() > 0;
        }
        ImageSource icon = IconLoader.LoadFile(s.CustomIconPath)
            ?? (v.IsRecycleBin ? RecycleBinHelper.LoadIconOrShell(v.BinFull) : IconLoader.Load(iconPath));
        BuildElement(v, icon, null);
        v.NormalIcon = icon;
        return v;
    }

    /// <summary>アイコン(または最小化ウィンドウのサムネイル)の見た目を作る。</summary>
    private void BuildElement(DockItemView v, ImageSource icon, ImageSource? thumb)
    {
        double size = S.IconSize;
        var scale = new ScaleTransform(1, 1);
        var origin = Pos switch
        {
            DockPosition.Left => new Point(0, 0.5),
            DockPosition.Right => new Point(1, 0.5),
            DockPosition.Top => new Point(0.5, 0),
            _ => new Point(0.5, 1),
        };

        var content = new Grid
        {
            Width = size,
            Height = size,
            VerticalAlignment = Pos == DockPosition.Top ? VerticalAlignment.Bottom : VerticalAlignment.Top,
            HorizontalAlignment = Pos == DockPosition.Left ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            RenderTransformOrigin = origin,
            RenderTransform = scale,
        };

        if (thumb != null)
        {
            var thumbImage = new Image { Source = thumb, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(thumbImage, BitmapScalingMode.HighQuality);
            var frame = new Border
            {
                Margin = new Thickness(size * 0.04, size * 0.14, size * 0.04, size * 0.14),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x80, 0x80, 0x80, 0x80)),
                Background = new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)),
                CornerRadius = new CornerRadius(3),
                Child = thumbImage,
            };
            var badge = new Image
            {
                Source = icon,
                Width = size * 0.45,
                Height = size * 0.45,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            RenderOptions.SetBitmapScalingMode(badge, BitmapScalingMode.HighQuality);
            content.Children.Add(frame);
            content.Children.Add(badge);
        }
        else
        {
            var image = new Image { Source = icon };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            content.Children.Add(image);
            v.MainImage = image;
        }

        System.Windows.Shapes.Shape dot = _dotImage != null
            ? new Rectangle { Width = _dotW, Height = _dotH }
            : new Ellipse { Width = 4, Height = 4 };
        dot.Fill = _dotBrush;
        dot.Visibility = Visibility.Hidden;
        dot.IsHitTestVisible = false;
        switch (Pos)
        {
            case DockPosition.Left:
                dot.HorizontalAlignment = HorizontalAlignment.Left;
                dot.VerticalAlignment = VerticalAlignment.Center;
                dot.Margin = new Thickness(3, 0, 0, 0);
                break;
            case DockPosition.Right:
                dot.HorizontalAlignment = HorizontalAlignment.Right;
                dot.VerticalAlignment = VerticalAlignment.Center;
                dot.Margin = new Thickness(0, 0, 3, 0);
                break;
            case DockPosition.Top:
                dot.HorizontalAlignment = HorizontalAlignment.Center;
                dot.VerticalAlignment = VerticalAlignment.Top;
                dot.Margin = new Thickness(0, 3, 0, 0);
                break;
            default:
                dot.HorizontalAlignment = HorizontalAlignment.Center;
                dot.VerticalAlignment = VerticalAlignment.Bottom;
                dot.Margin = new Thickness(0, 0, 0, 3);
                break;
        }

        var bounce = new TranslateTransform();
        var grid = new Grid
        {
            Width = Vertical ? size + BottomPad : size,
            Height = Vertical ? size : size + BottomPad,
            RenderTransform = bounce,
            Tag = v,
            // 位置が決まる(次の Layout)までは見えないようにする(左上に一瞬出てしまうのを防ぐ)
            Opacity = 0,
        };
        grid.Children.Add(content);
        grid.Children.Add(dot);

        grid.MouseLeftButtonDown += Item_MouseLeftButtonDown;
        grid.MouseMove += Item_MouseMove;
        grid.MouseLeftButtonUp += Item_MouseLeftButtonUp;
        grid.LostMouseCapture += Item_LostMouseCapture;
        grid.MouseRightButtonUp += Item_MouseRightButtonUp;

        v.Element = grid;
        v.Dot = dot;
        v.Scale = scale;
        v.Bounce = bounce;
        Root.Children.Add(grid);
    }

    // ------------------------------------------------------------ 毎フレーム処理

    /// <summary>区切り線で分けるグループ(DockItemView.DisplayGroup を参照)</summary>
    private static int GroupOf(DockItemView v) => v.DisplayGroup;

    private static double GapBefore(List<DockItemView> list, int i) =>
        i <= 0 ? 0 : Gap + (GroupOf(list[i]) != GroupOf(list[i - 1]) ? SepExtra : 0);

    private void OnTick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;

        if ((now - _lastFsCheck).TotalMilliseconds > 500)
        {
            _lastFsCheck = now;
            bool ownOverlay = FolderPopupOpen || _previewFor != null || _animating.Count > 0;
            bool fs = !ownOverlay && S.HideInFullScreen && ProcessHelper.IsForegroundFullScreen(_hwnd);
            if (fs && !_fullscreenHidden) { _fullscreenHidden = true; Hide(); }
            else if (!fs && _fullscreenHidden) { _fullscreenHidden = false; Show(); }
        }
        if (_fullscreenHidden) return;

        if ((now - _lastWatch).TotalMilliseconds > 1000)
        {
            _lastWatch = now;
            CheckPlacement();
        }

        bool anyLaunching = false;
        foreach (var v in _items) if (v.Launching) { anyLaunching = true; break; }
        if (!_checking && (now - _lastRunningCheck).TotalMilliseconds > (anyLaunching ? 500 : 2000))
            RefreshRunning();

        if (S.ShowRunningApps || S.ShowMinimizedWindows || S.ShowRecentApps)
        {
            if ((now - _lastTrack).TotalMilliseconds > 500)
            {
                _lastTrack = now;
                try { ApplyWindowInfos(WindowTracker.Enumerate()); } catch { }
            }
        }

        if (!NativeMethods.GetCursorPos(out var pt)) return;
        if (S.AnimateMinimize || S.ShowMinimizedWindows) MaybeCaptureForeground(pt, now);

        Point p;
        try { p = PointFromScreen(new Point(pt.X, pt.Y)); }
        catch { return; }

        SyncTray(now);

        bool changed = false;

        // 追加・削除のアニメーション
        bool removedAny = false;
        foreach (var v in _items)
        {
            double gd = v.TargetGrow - v.Grow;
            if (Math.Abs(gd) > 0.002) { v.Grow += gd * 0.25; changed = true; }
            else if (v.Grow != v.TargetGrow) { v.Grow = v.TargetGrow; changed = true; }
        }
        removedAny |= RemoveFinished(_runningViews);
        removedAny |= RemoveFinished(_recentViews);
        removedAny |= RemoveFinished(_minViews);
        removedAny |= RemoveFinished(_trayViews);
        if (removedAny) { Recompose(); changed = true; }

        double size = S.IconSize;
        double maxCur = 1;
        foreach (var v in _items) if (v.CurScale > maxCur) maxCur = v.CurScale;
        double u = AlongOf(p), dep = DepthOf(p);
        double zoneDepth = S.BottomMargin + _barH + 4 + size * (maxCur - 1);
        bool visibleEnough = _hideProgress < 0.3;
        bool inZone = visibleEnough && u >= _barStart - 6 && u <= _barStart + _barLen + 6 && dep >= 0 && dep <= zoneDepth;
        // 自動的に隠しているときに Dock を呼び出す画面端の細い領域
        bool atEdge = u >= 0 && u <= _len && dep >= -1 && dep <= 4;

        // 目標倍率(静止時のレイアウト中心との距離で決める)
        int n = _items.Count;
        double range = size * 2.5;
        bool magnify = inZone && !_dragging;
        double x = 0;
        var centers = new double[n];
        for (int i = 0; i < n; i++)
        {
            x += GapBefore(_items, i);
            double w = size * _items[i].Grow;
            centers[i] = x + w / 2;
            x += w;
        }
        double restLeft = (_len - x) / 2;
        for (int i = 0; i < n; i++)
        {
            var v = _items[i];
            double target = 1;
            if (magnify)
            {
                double t = Math.Abs(u - (restLeft + centers[i])) / range;
                if (t < 1) target = 1 + (S.MaxScale - 1) * 0.5 * (1 + Math.Cos(Math.PI * t));
            }
            double d = target - v.CurScale;
            if (Math.Abs(d) > 0.002) { v.CurScale += d * 0.32; changed = true; }
            else if (v.CurScale != target) { v.CurScale = target; changed = true; }
        }
        if (magnify && _lastAlong != u) { _lastAlong = u; changed = true; }

        // ホバー中の項目
        int hover = -1;
        if (magnify && !_menuOpen)
        {
            for (int i = 0; i < n; i++)
            {
                var v = _items[i];
                if (v.Removing) continue;
                if (u >= v.CellLeft && u <= v.CellLeft + v.CellWidth) { hover = i; break; }
            }
        }
        if (hover != _hoverIndex) { _hoverIndex = hover; changed = true; }

        var hoverView = hover >= 0 ? _items[hover] : null;
        if (!ReferenceEquals(hoverView, _hoverView))
        {
            _hoverView = hoverView;
            _hoverSince = now;
        }
        if (UpdatePreview(hoverView, pt, now)) changed = true;

        // 自動的に隠す
        if (S.AutoHide)
        {
            if (now < _forceShowUntil)
            {
                _autoHidden = false;
                _outsideSince = DateTime.MaxValue;
            }
            else if (_autoHidden)
            {
                if (atEdge) { _autoHidden = false; _outsideSince = DateTime.MaxValue; }
            }
            else if (!_menuOpen && !_dragging && _pressed == null && _previewFor == null)
            {
                // 画面端にマウスがある間は「表示する側」の領域なので、隠す判定には入れない。
                // (入れると、端で表示 → すぐ隠す → また表示…を繰り返して揺れる)
                if (inZone || atEdge) _outsideSince = DateTime.MaxValue;
                else
                {
                    if (_outsideSince == DateTime.MaxValue) _outsideSince = now;
                    if ((now - _outsideSince).TotalMilliseconds > 500) _autoHidden = true;
                }
            }
        }
        else
        {
            _autoHidden = false;
        }
        double hideTarget = _autoHidden ? 1 : 0;
        double hd = hideTarget - _hideProgress;
        if (Math.Abs(hd) > 0.002) { _hideProgress += hd * 0.22; changed = true; }
        else if (_hideProgress != hideTarget) { _hideProgress = hideTarget; changed = true; }

        if (changed || _dirty)
        {
            _dirty = false;
            Layout();
        }
    }

    private bool RemoveFinished(List<DockItemView> list)
    {
        bool any = false;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var v = list[i];
            if (v.Removing && v.Grow < 0.02)
            {
                Root.Children.Remove(v.Element);
                list.RemoveAt(i);
                any = true;
            }
        }
        return any;
    }

    private void PlaceGrid(DockItemView v, double along)
    {
        double size = S.IconSize;
        double m = S.BottomMargin;
        switch (Pos)
        {
            case DockPosition.Left:
                Canvas.SetLeft(v.Element, m);
                Canvas.SetTop(v.Element, along - size / 2);
                break;
            case DockPosition.Right:
                Canvas.SetLeft(v.Element, _thick - m - (size + BottomPad));
                Canvas.SetTop(v.Element, along - size / 2);
                break;
            case DockPosition.Top:
                Canvas.SetLeft(v.Element, along - size / 2);
                Canvas.SetTop(v.Element, m);
                break;
            default:
                Canvas.SetLeft(v.Element, along - size / 2);
                Canvas.SetTop(v.Element, _thick - m - BottomPad - size);
                break;
        }
    }

    private void Layout()
    {
        double size = S.IconSize;
        double m = S.BottomMargin;
        int n = _items.Count;

        List<DockItemView> list = _items;
        if (_dragging && _pressed != null)
        {
            list = BuildOrder(_pressed, _dragInsertIndex);
        }

        double content = 0;
        for (int i = 0; i < list.Count; i++)
            content += GapBefore(list, i) + size * list[i].CurScale * list[i].Grow;

        _barH = size + TopPad + BottomPad;
        _barLen = n == 0 ? (Vertical ? 200 : 300) : content + PadH * 2;
        _barStart = (_len - _barLen) / 2;

        double bx, by, bw, bh;
        switch (Pos)
        {
            case DockPosition.Left:
                bx = m; by = _barStart; bw = _barH; bh = _barLen; break;
            case DockPosition.Right:
                bx = _thick - m - _barH; by = _barStart; bw = _barH; bh = _barLen; break;
            case DockPosition.Top:
                bx = _barStart; by = m; bw = _barLen; bh = _barH; break;
            default:
                bx = _barStart; by = _thick - m - _barH; bw = _barLen; bh = _barH; break;
        }
        Bar.Width = bw;
        Bar.Height = bh;
        Canvas.SetLeft(Bar, bx);
        Canvas.SetTop(Bar, by);
        PlaceBackground(bx, by, bw, bh);

        double x = (_len - content) / 2;
        int sepIndex = 0;
        for (int i = 0; i < list.Count; i++)
        {
            var v = list[i];
            double gb = GapBefore(list, i);
            if (i > 0 && GroupOf(list[i]) != GroupOf(list[i - 1]) && sepIndex < _seps.Length)
                PlaceSeparator(_seps[sepIndex++], x + gb / 2, bx, by, size);
            x += gb;

            double eff = v.CurScale * v.Grow;
            double w = size * eff;
            v.CellLeft = x;
            v.CellWidth = w;
            v.Scale.ScaleX = eff;
            v.Scale.ScaleY = eff;
            bool beingDragged = _dragging && v == _pressed;
            if (beingDragged)
            {
                Canvas.SetLeft(v.Element, Math.Max(0, _dragPoint.X - size / 2));
                Canvas.SetTop(v.Element, Math.Max(0, _dragPoint.Y - size / 2));
            }
            else
            {
                PlaceGrid(v, x + w / 2);
                v.Element.Opacity = v.Hidden ? 0 : Math.Min(1.0, v.Grow * 1.6);
            }
            x += w;
        }
        for (; sepIndex < _seps.Length; sepIndex++) _seps[sepIndex].Visibility = Visibility.Collapsed;

        EmptyHint.Visibility = n == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (n == 0)
        {
            EmptyHint.TextWrapping = Vertical ? TextWrapping.Wrap : TextWrapping.NoWrap;
            EmptyHint.TextAlignment = TextAlignment.Center;
            EmptyHint.MaxWidth = Vertical ? Math.Max(10, _barH - 12) : double.PositiveInfinity;
            EmptyHint.Text = Vertical ? "ここにドロップして追加" : "ここにファイルやフォルダーをドロップして追加";
            EmptyHint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(EmptyHint, bx + (bw - EmptyHint.DesiredSize.Width) / 2);
            Canvas.SetTop(EmptyHint, by + (bh - EmptyHint.DesiredSize.Height) / 2);
        }

        double off = _hideProgress * (_barH + m + 12);
        switch (Pos)
        {
            case DockPosition.Left: HideTransform.X = -off; HideTransform.Y = 0; break;
            case DockPosition.Right: HideTransform.X = off; HideTransform.Y = 0; break;
            case DockPosition.Top: HideTransform.X = 0; HideTransform.Y = -off; break;
            default: HideTransform.X = 0; HideTransform.Y = off; break;
        }
        UpdateDropHint();
        UpdateLabel();
    }

    /// <summary>ファイルをドラッグ中の「このアプリで開く」対象を示す枠。</summary>
    private void UpdateDropHint()
    {
        var v = _dropTarget;
        if (v == null || v.Removing || !_items.Contains(v))
        {
            _dropHint.Visibility = Visibility.Collapsed;
            return;
        }
        double size = S.IconSize, m = S.BottomMargin;
        double h = size * v.CurScale, w = v.CellWidth;
        const double pad = 4;
        double x, y, bw, bh;
        switch (Pos)
        {
            case DockPosition.Left:
                x = m + BottomPad; y = v.CellLeft; bw = h; bh = w; break;
            case DockPosition.Right:
                x = _thick - (m + BottomPad + h); y = v.CellLeft; bw = h; bh = w; break;
            case DockPosition.Top:
                x = v.CellLeft; y = m + BottomPad; bw = w; bh = h; break;
            default:
                x = v.CellLeft; y = _thick - (m + BottomPad + h); bw = w; bh = h; break;
        }
        _dropHint.Width = bw + pad * 2;
        _dropHint.Height = bh + pad * 2;
        Canvas.SetLeft(_dropHint, x - pad);
        Canvas.SetTop(_dropHint, y - pad);
        _dropHint.Visibility = Visibility.Visible;
    }

    private void PlaceSeparator(Border sep, double along, double bx, double by, double size)
    {
        sep.Visibility = Visibility.Visible;
        if (_sepImage != null)
        {
            // 画像の比率のまま、Dock の太さいっぱいに置く
            double thick = _barH;
            double alongLen = thick * _sepAlongRatio;
            if (Vertical)
            {
                sep.Width = thick;
                sep.Height = alongLen;
                Canvas.SetLeft(sep, bx);
                Canvas.SetTop(sep, along - alongLen / 2);
            }
            else
            {
                sep.Width = alongLen;
                sep.Height = thick;
                Canvas.SetLeft(sep, along - alongLen / 2);
                Canvas.SetTop(sep, by);
            }
            return;
        }

        double len = size * 0.75;
        if (Vertical)
        {
            sep.Width = len;
            sep.Height = 1.5;
            Canvas.SetLeft(sep, bx + (_barH - len) / 2);
            Canvas.SetTop(sep, along - 0.75);
        }
        else
        {
            sep.Width = 1.5;
            sep.Height = len;
            Canvas.SetLeft(sep, along - 0.75);
            Canvas.SetTop(sep, by + (_barH - len) / 2);
        }
    }

    private void UpdateLabel()
    {
        string? text = null;
        double u = 0, tip = 0; // u: 並び方向の位置 / tip: 画面端からのアイコン先端までの距離
        double size = S.IconSize;

        if (_dragging && _pressed != null)
        {
            if (_willRemove) text = "削除";
            u = AlongOf(_dragPoint);
            tip = DepthOf(_dragPoint) + size / 2;
        }
        else if (!_menuOpen && _hoverIndex >= 0 && _hoverIndex < _items.Count
                 && (S.ShowLabels || _items[_hoverIndex].Kind == DockItemKind.Tray)   // トレイのツールチップは常に出す
                 && !ReferenceEquals(_items[_hoverIndex], _previewFor)
                 && !ReferenceEquals(_items[_hoverIndex], _fanFor))
        {
            var v = _items[_hoverIndex];
            text = v.DisplayName;
            u = v.CellLeft + v.CellWidth / 2;
            tip = S.BottomMargin + BottomPad + size * v.CurScale;
        }

        if (text == null) { HoverLabel.Visibility = Visibility.Collapsed; return; }

        HoverLabelText.Text = text;
        if (!_dragging && _hoverIndex >= 0 && _hoverIndex < _items.Count && _items[_hoverIndex].Kind == DockItemKind.Tray)
        {
            // トレイアイコンのツールチップは、折り返して全文を表示する
            if (string.IsNullOrWhiteSpace(S.TrayTipFontFamily)) HoverLabelText.ClearValue(TextBlock.FontFamilyProperty);
            else HoverLabelText.FontFamily = new FontFamily(S.TrayTipFontFamily);
            HoverLabelText.FontSize = S.TrayTipFontSize;
            HoverLabelText.TextTrimming = TextTrimming.None;
            HoverLabelText.TextWrapping = TextWrapping.Wrap;
            HoverLabelText.MaxWidth = Vertical ? _labelReserve - 40 : Math.Max(120, Math.Min(600, _len - 40));
        }
        else
        {
            UpdateLabelFont();
            HoverLabelText.TextTrimming = TextTrimming.CharacterEllipsis;
            HoverLabelText.TextWrapping = TextWrapping.NoWrap;
            HoverLabelText.MaxWidth = Vertical ? _labelReserve - 40 : 600;
        }
        HoverLabel.Visibility = Visibility.Visible;
        // 文字を変えた直後は、親の Border が前の大きさを返すので、測り直させる(位置がずれて表示されないように)
        HoverLabel.InvalidateMeasure();
        HoverLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double lw = HoverLabel.DesiredSize.Width, lh = HoverLabel.DesiredSize.Height;
        switch (Pos)
        {
            case DockPosition.Left:
                Canvas.SetLeft(HoverLabel, tip + 8);
                Canvas.SetTop(HoverLabel, Math.Clamp(u - lh / 2, 4, Math.Max(4, _len - lh - 4)));
                break;
            case DockPosition.Right:
                Canvas.SetLeft(HoverLabel, Math.Max(0, _thick - tip - lw - 8));
                Canvas.SetTop(HoverLabel, Math.Clamp(u - lh / 2, 4, Math.Max(4, _len - lh - 4)));
                break;
            case DockPosition.Top:
                Canvas.SetLeft(HoverLabel, Math.Clamp(u - lw / 2, 4, Math.Max(4, _len - lw - 4)));
                Canvas.SetTop(HoverLabel, tip + 8);
                break;
            default:
                Canvas.SetLeft(HoverLabel, Math.Clamp(u - lw / 2, 4, Math.Max(4, _len - lw - 4)));
                Canvas.SetTop(HoverLabel, Math.Max(0, _thick - tip - lh - 8));
                break;
        }
    }

    // ------------------------------------------------------------ 起動中の判定

    private async void RefreshRunning()
    {
        _checking = true;
        _lastRunningCheck = DateTime.UtcNow;
        try
        {
            var set = await Task.Run(ProcessHelper.GetRunningExePaths);

            // ごみ箱のアイコンを、空 / いっぱいで切り替える
            if (_binView != null)
            {
                long count = await Task.Run(RecycleBinHelper.GetItemCount);
                var bin = _binView;
                if (count >= 0 && bin != null)
                {
                    bool full = count > 0;
                    if (bin.BinFull != full)
                    {
                        bin.BinFull = full;
                        if (bin.MainImage != null && IconLoader.LoadFile(bin.Setting.CustomIconPath) == null)
                            bin.MainImage.Source = RecycleBinHelper.LoadIconOrShell(full);
                    }
                }
            }
            foreach (var v in _pinnedViews.Concat(_recentViews))
            {
                bool run = (v.IsExe && set.Contains(v.ExePath)) || v.Windows.Count > 0;
                v.Running = run;
                v.Dot.Visibility = run && S.ShowRunningIndicator ? Visibility.Visible : Visibility.Hidden;
                if (v.Launching && (run || (DateTime.UtcNow - v.LaunchStart).TotalSeconds > 8)) StopBounce(v);
            }
        }
        catch
        {
        }
        finally
        {
            _checking = false;
        }
    }

    private static void StopBounce(DockItemView v)
    {
        v.Launching = false;
        v.Bounce.BeginAnimation(TranslateTransform.XProperty, null);
        v.Bounce.BeginAnimation(TranslateTransform.YProperty, null);
        v.Bounce.X = 0;
        v.Bounce.Y = 0;
    }

    // ------------------------------------------------------------ 起動・前面表示

    private void OnItemClick(DockItemView v)
    {
        ClosePreview();
        if (v.Kind == DockItemKind.TrayOverflow)
        {
            OpenTrayOverflow(v);
            return;
        }
        if (v.Kind == DockItemKind.Minimized)
        {
            RestoreMinimizedWindow(v.Hwnd);
            return;
        }
        if (v.IsRecycleBin)
        {
            OpenRecycleBin();
            return;
        }
        if (v.Kind == DockItemKind.Pinned && v.IsFolder && v.Setting.FolderMode != FolderViewMode.Open)
        {
            OpenFolder(v);
            return;
        }
        if (v.Windows.Count > 0)
        {
            ActivateApp(v);
            return;
        }
        Launch(v);
    }

    // ------------------------------------------------------------ フォルダーのファン表示

    private void UpdateLabelFont()
    {
        if (string.IsNullOrWhiteSpace(S.LabelFontFamily)) HoverLabelText.ClearValue(TextBlock.FontFamilyProperty);
        else HoverLabelText.FontFamily = new FontFamily(S.LabelFontFamily);
        HoverLabelText.FontSize = S.LabelFontSize;
    }

    private static ImageSource? _folderOpenIcon;
    private static ImageSource? _openArrowIcon;

    private static ImageSource? LoadPackImage(string fileName)
    {
        try
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.UriSource = new Uri("pack://application:,,,/Assets/" + fileName, UriKind.Absolute);
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>ファン表示中の、Dock のフォルダーアイコン</summary>
    private static ImageSource? FolderOpenIcon => _folderOpenIcon ??= LoadPackImage("FolderOpenIcon.png");

    /// <summary>ファン表示の「エクスプローラーで開く」のアイコン</summary>
    private static ImageSource? OpenArrowIcon => _openArrowIcon ??= LoadPackImage("OpenArrow.png");

    private void OnFanDismissed()
    {
        // フォルダーのアイコンを元に戻す
        var f = _fanFor;
        _fanFor = null;
        if (f?.MainImage != null && f.NormalIcon != null) f.MainImage.Source = f.NormalIcon;

        // ファン表示の後も Dock が急に消えないよう、少しの間だけ表示を保つ(その後は通常どおり自動で隠れる)
        _forceShowUntil = DateTime.UtcNow.AddMilliseconds(1500);
        _autoHidden = false;
        _fullscreenHidden = false;
        if (!IsVisible) Show();
        NativeMethods.SetWindowPos(_hwnd, new IntPtr(-1), 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        _dirty = true;
    }

    private void PrepareFan()
    {
        if (!S.FanReuseWindow || _fan != null) return;
        _fan = new FanWindow();
        _fan.Dismissed += OnFanDismissed;
        var area = GetWorkAreaDip(out var areaPx);
        _fan.Prepare(area.Width, area.Height, areaPx);
    }

    /// <summary>フォルダーの表示方法(自動・ファン・グリッド・リスト)に合わせて開く。</summary>
    private void OpenFolder(DockItemView v)
    {
        var mode = v.Setting.FolderMode;
        if (mode == FolderViewMode.Auto)
        {
            // 通常はファン表示。表示件数(最大件数)を超えるときは、全部見えるグリッド表示にする
            mode = FanWindow.HasMoreThan(v.FolderPath, Math.Max(1, v.Setting.FolderMaxItems))
                ? FolderViewMode.Grid : FolderViewMode.Fan;
        }
        if (mode is FolderViewMode.Grid or FolderViewMode.List) OpenPopup(v, mode == FolderViewMode.Grid);
        else OpenFan(v);
    }

    /// <summary>グリッド表示・リスト表示</summary>
    private void OpenPopup(DockItemView v, bool grid)
    {
        _fan?.Dismiss();
        _popup?.Dismiss();
        var p = new FolderPopupWindow();
        p.Dismissed += OnFanDismissed;
        _popup = p;

        FontFamily? font = string.IsNullOrWhiteSpace(S.LabelFontFamily) ? null : new FontFamily(S.LabelFontFamily);
        var area = GetWorkAreaDip(out var areaPx);
        var req = new FanRequest
        {
            FolderPath = v.FolderPath,
            FolderIcon = OpenArrowIcon ?? IconLoader.LoadFile(v.Setting.CustomIconPath) ?? IconLoader.Load(v.FolderPath),
            Sort = v.Setting.FolderSort,
            Max = v.Setting.FolderMaxItems,
            Origin = ItemCenterScreenDip(v),
            IconExtent = S.IconSize * v.CurScale / 2,
            Pos = Pos,
            IconSize = S.IconSize,
            Area = area,
            AreaPx = areaPx,
            Font = font,
            FontSize = S.LabelFontSize,
            Light = ThemeHelper.IsLight(),
        };
        _fanFor = v;
        _forceShowUntil = DateTime.MaxValue;
        _autoHidden = false;

        // 開いている間は、Dock のフォルダーアイコンを「開いている」ことを示す画像に変える
        var openIcon = FolderOpenIcon;
        if (openIcon != null && v.MainImage != null) v.MainImage.Source = openIcon;

        p.Open(req, grid);
    }

    private void OpenFan(DockItemView v)
    {
        _popup?.Dismiss();
        var swFan = System.Diagnostics.Stopwatch.StartNew();
        _fan?.Dismiss();
        // 作り置きしたウィンドウがあれば使い回す(毎回作ると約 45ms かかる)。FanReuseWindow が false なら、従来どおり毎回作り直す
        if (_fan == null || !_fan.IsUsable || !S.FanReuseWindow)
        {
            if (_fan != null)
            {
                _fan.Dismissed -= OnFanDismissed;
                if (_fan.IsUsable) _fan.Close();
            }
            _fan = new FanWindow();
            _fan.Dismissed += OnFanDismissed;
        }
        _fan.Reusable = S.FanReuseWindow;

        FontFamily? font = string.IsNullOrWhiteSpace(S.LabelFontFamily) ? null : new FontFamily(S.LabelFontFamily);
        var fanArea = GetWorkAreaDip(out var fanAreaPx);
        var req = new FanRequest
        {
            FolderPath = v.FolderPath,
            FolderIcon = OpenArrowIcon ?? IconLoader.LoadFile(v.Setting.CustomIconPath) ?? IconLoader.Load(v.FolderPath),
            Sort = v.Setting.FolderSort,
            Max = v.Setting.FolderMaxItems,
            Origin = ItemCenterScreenDip(v),
            IconExtent = S.IconSize * v.CurScale / 2,
            Pos = Pos,
            IconSize = S.IconSize,
            Area = fanArea,
            AreaPx = fanAreaPx,
            Font = font,
            FontSize = S.LabelFontSize,
            Light = ThemeHelper.IsLight(),
        };
        _fanFor = v;
        _forceShowUntil = DateTime.MaxValue;
        _autoHidden = false;

        // ファン表示中は、Dock のフォルダーアイコンを「開いている」ことを示す画像に変える
        var openIcon = FolderOpenIcon;
        if (openIcon != null && v.MainImage != null) v.MainImage.Source = openIcon;

        double tPrep = swFan.Elapsed.TotalMilliseconds;
        _fan.Open(req);
        AppLog.Write($"fan OpenFan: prepare(dismiss+new FanWindow+request)={tPrep:F1}ms Open()={swFan.Elapsed.TotalMilliseconds - tPrep:F1}ms total={swFan.Elapsed.TotalMilliseconds:F1}ms");
    }

    private void ActivateApp(DockItemView v)
    {
        // アクティブなアプリのアイコンをクリックしたら最小化(タスクバーと同じ動き)
        if (S.ClickMinimize)
        {
            IntPtr fg = NativeMethods.GetForegroundWindow();
            var active = v.Windows.FirstOrDefault(w => w.Hwnd == fg && !w.Minimized);
            if (active != null)
            {
                MinimizeWindow(active.Hwnd);
                return;
            }
        }

        var visible = v.Windows.FirstOrDefault(w => !w.Minimized);
        if (visible != null) ProcessHelper.ActivateWindow(visible.Hwnd);
        else RestoreMinimizedWindow(v.Windows[0].Hwnd);
    }

    private void ActivateWindowInfo(WinInfo w)
    {
        if (w.Minimized || NativeMethods.IsIconic(w.Hwnd)) RestoreMinimizedWindow(w.Hwnd);
        else ProcessHelper.ActivateWindow(w.Hwnd);
    }

    private void Launch(DockItemView v)
    {
        if (v.Running && v.IsExe && ProcessHelper.ActivateWindowOf(v.ExePath)) return;
        if (!StartProcess(v.Setting, false)) return;
        BounceItem(v);
    }

    /// <summary>起動中を示すバウンス(跳ねる)アニメーション。</summary>
    private void BounceItem(DockItemView v)
    {
        v.Launching = true;
        v.LaunchStart = DateTime.UtcNow;
        double dist = S.IconSize * 0.55 * (Pos is DockPosition.Left or DockPosition.Top ? 1 : -1);
        var anim = new DoubleAnimation(0, dist, TimeSpan.FromMilliseconds(280))
        {
            AutoReverse = true,
            RepeatBehavior = new RepeatBehavior(4),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        v.Bounce.BeginAnimation(Vertical ? TranslateTransform.XProperty : TranslateTransform.YProperty, anim);
        _lastRunningCheck = DateTime.MinValue;
    }

    /// <summary>ドロップされたファイルを、このアイコンのアプリで開く。</summary>
    private void OpenFilesWith(DockItemView v, string[] files)
    {
        string exe = v.ExePath;
        string args = "";
        string workDir = "";
        if (v.Setting.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
            && ShellHelper.TryResolveShortcut(v.Setting.Path, out _, out var lnkArgs, out var lnkDir))
        {
            args = lnkArgs;
            workDir = lnkDir;
        }
        if (!string.IsNullOrWhiteSpace(v.Setting.Arguments))
            args = (args.Length > 0 ? args + " " : "") + v.Setting.Arguments;
        string fileArgs = string.Join(" ", files.Select(f => "\"" + f + "\""));
        args = (args.Length > 0 ? args + " " : "") + fileArgs;
        if (string.IsNullOrWhiteSpace(workDir)) workDir = Path.GetDirectoryName(exe) ?? "";

        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = true, Arguments = args };
            if (Directory.Exists(workDir)) psi.WorkingDirectory = workDir;
            Process.Start(psi)?.Dispose();
            BounceItem(v);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"ファイルを開けませんでした。\n{exe}\n\n{ex.Message}", "DockDockle", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static bool StartProcess(DockItemSetting s, bool admin)
    {
        try
        {
            var psi = new ProcessStartInfo(s.Path) { UseShellExecute = true };
            if (!string.IsNullOrWhiteSpace(s.Arguments)) psi.Arguments = s.Arguments;
            if (admin) psi.Verb = "runas";
            if (File.Exists(s.Path))
            {
                var dir = Path.GetDirectoryName(s.Path);
                if (!string.IsNullOrEmpty(dir)) psi.WorkingDirectory = dir;
            }
            Process.Start(psi)?.Dispose();
            return true;
        }
        catch (Win32Exception ex)
        {
            if (ex.NativeErrorCode != 1223) // UAC キャンセル以外はエラー表示
                MessageBox.Show($"起動できませんでした。\n{s.Path}\n\n{ex.Message}", "DockDockle", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"起動できませんでした。\n{s.Path}\n\n{ex.Message}", "DockDockle", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    // ------------------------------------------------------------ 起動中アプリ・最小化ウィンドウの管理

    private static string GetAppName(string exePath)
    {
        try
        {
            var desc = FileVersionInfo.GetVersionInfo(exePath).FileDescription;
            if (!string.IsNullOrWhiteSpace(desc)) return desc!;
        }
        catch
        {
        }
        return Path.GetFileNameWithoutExtension(exePath);
    }

    private static string IconPathFor(WinInfo w) =>
        w.Aumid != null ? @"shell:AppsFolder\" + w.Aumid : w.ExePath;

    private void ApplyWindowInfos(List<WinInfo> infos)
    {
        _lastInfos = infos;
        var now = DateTime.UtcNow;

        // 「Dock に表示しないアプリ」(登録アプリは対象外)のウィンドウは、起動中・最小化・最近使ったの対象から外す
        var hidden = HiddenKeys();
        if (hidden.Count > 0)
            foreach (var pv in _pinnedViews) hidden.Remove(pv.AppKey);
        var shown = hidden.Count == 0 ? infos : infos.Where(w => !hidden.Contains(w.Key)).ToList();

        var groups = new Dictionary<string, List<WinInfo>>();
        foreach (var w in shown)
        {
            if (!groups.TryGetValue(w.Key, out var l)) groups[w.Key] = l = new List<WinInfo>();
            l.Add(w);
        }

        bool structural = false;
        var empty = new List<WinInfo>();

        // 登録項目
        var pinnedKeys = new HashSet<string>();
        foreach (var v in _pinnedViews)
        {
            pinnedKeys.Add(v.AppKey);
            v.Windows = groups.TryGetValue(v.AppKey, out var l) ? l : empty;
            if (v.Windows.Count > 0 && !v.Running)
            {
                v.Running = true;
                v.Dot.Visibility = S.ShowRunningIndicator ? Visibility.Visible : Visibility.Hidden;
            }
        }

        // 登録していない起動中アプリ
        if (S.ShowRunningApps)
        {
            foreach (var v in _runningViews)
            {
                if (v.Removing) continue;
                if (groups.TryGetValue(v.AppKey, out var l) && !pinnedKeys.Contains(v.AppKey)) v.Windows = l;
                else { v.Removing = true; v.TargetGrow = 0; structural = true; }
            }
            foreach (var kv in groups)
            {
                if (pinnedKeys.Contains(kv.Key)) continue;
                if (_runningViews.Any(r => r.AppKey == kv.Key && !r.Removing)) continue;
                _runningViews.Add(CreateRunningView(kv.Key, kv.Value));
                structural = true;
            }
        }
        else
        {
            foreach (var v in _runningViews)
                if (!v.Removing) { v.Removing = true; v.TargetGrow = 0; structural = true; }
        }

        // 最小化されたウィンドウ
        if (S.ShowMinimizedWindows)
        {
            var minimized = shown.Where(w => w.Minimized).ToDictionary(w => w.Hwnd);
            foreach (var v in _minViews)
            {
                if (v.Removing || _animating.Contains(v.Hwnd)) continue;
                if (!minimized.ContainsKey(v.Hwnd) && (now - v.Born).TotalSeconds > 1.5)
                {
                    v.Removing = true;
                    v.TargetGrow = 0;
                    structural = true;
                }
            }
            foreach (var w in minimized.Values)
            {
                if (_minViews.Any(v => v.Hwnd == w.Hwnd && !v.Removing)) continue;
                _snaps.TryGetValue(w.Hwnd, out var snap);
                EnsureMinimizedView(w, snap, false);
                structural = true;
            }
        }
        else
        {
            foreach (var v in _minViews)
                if (!v.Removing) { v.Removing = true; v.TargetGrow = 0; structural = true; }
        }

        // 最近使った登録外のアプリ
        var excludedKeys = new HashSet<string>(pinnedKeys);
        excludedKeys.UnionWith(hidden);
        RecordRecentApp(shown, excludedKeys);
        if (SyncRecentViews(groups, excludedKeys)) structural = true;

        PruneSnapshots(infos);
        if (structural) Recompose();
    }

    /// <summary>「Dock に表示しないアプリ」のキー(AppKey と同じ形式)。</summary>
    private HashSet<string> HiddenKeys()
    {
        var set = new HashSet<string>();
        foreach (var h in S.HiddenApps)
            if (!string.IsNullOrWhiteSpace(h)) set.Add(WindowTracker.KeyForPath(h));
        return set;
    }

    /// <summary>Dock に表示しないアプリか(Dock に登録しているアプリは、登録が優先)。</summary>
    private bool IsHiddenApp(string key)
    {
        if (S.HiddenApps.Count == 0) return false;
        if (_pinnedViews.Any(p => p.AppKey == key)) return false;
        return HiddenKeys().Contains(key);
    }

    /// <summary>起動中・最近使ったアプリのアイコンを、Dock に表示しないアプリに加える。</summary>
    private void HideAppFromDock(DockItemView v)
    {
        if (!S.HiddenApps.Any(h => string.Equals(h, v.Setting.Path, StringComparison.OrdinalIgnoreCase)))
        {
            S.HiddenApps.Add(v.Setting.Path);
            S.Save();
        }
        if (_lastInfos != null) ApplyWindowInfos(_lastInfos);
    }

    private DockItemView CreateRunningView(string key, List<WinInfo> wins)
    {
        var first = wins[0];
        var setting = new DockItemSetting
        {
            Path = IconPathFor(first),
            Name = first.Aumid != null ? first.Title : GetAppName(first.ExePath),
        };
        var v = new DockItemView
        {
            Setting = setting,
            Kind = DockItemKind.Running,
            AppKey = key,
            ExePath = first.ExePath,
            IsExe = first.Aumid == null,
            Windows = wins,
            Running = true,
        };
        BuildElement(v, IconLoader.Load(setting.Path), null);
        v.Grow = 0;
        v.TargetGrow = 1;
        v.Dot.Visibility = S.ShowRunningIndicator ? Visibility.Visible : Visibility.Hidden;
        return v;
    }

    // ---- 最近使った登録外のアプリ ----

    /// <summary>
    /// 登録していないアプリが前面(アクティブ)になったら、履歴の先頭に記録する。
    /// 一度も前面にならないアプリ(タスクトレイに入って起動するもの、最小化で起動するもの)は記録されない。
    /// </summary>
    private void RecordRecentApp(List<WinInfo> infos, HashSet<string> pinnedKeys)
    {
        if (!S.ShowRecentApps) return;
        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == _hwnd || fg == _lastRecordedForeground) return;
        _lastRecordedForeground = fg;

        var w = infos.FirstOrDefault(i => i.Hwnd == fg && !i.Minimized);
        if (w == null)
        {
            // 前面のウィンドウがダイアログなどのとき: 同じアプリの、最小化していないウィンドウを探す
            NativeMethods.GetWindowThreadProcessId(fg, out uint pid);
            string? path = ProcessHelper.GetProcessPath(pid);
            if (path != null)
            {
                string key = path.ToLowerInvariant();
                w = infos.FirstOrDefault(i => !i.Minimized && i.Key == key);
            }
        }
        if (w == null || pinnedKeys.Contains(w.Key)) return;
        if (w.Key.StartsWith("uwp:", StringComparison.Ordinal) && w.Aumid == null) return; // 起動できないもの

        string appPath = IconPathFor(w);
        var list = S.RecentApps;
        int idx = list.FindIndex(r => string.Equals(r.Path, appPath, StringComparison.OrdinalIgnoreCase));
        if (idx == 0) return;
        if (idx > 0) list.RemoveAt(idx);
        list.Insert(0, new RecentAppEntry
        {
            Path = appPath,
            Name = w.Aumid != null ? w.Title : GetAppName(w.ExePath),
        });
        if (list.Count > AppSettings.MaxStoredRecentApps)
            list.RemoveRange(AppSettings.MaxStoredRecentApps, list.Count - AppSettings.MaxStoredRecentApps);
        S.Save();
    }

    private bool RecentAppExists(string path)
    {
        if (_recentExists.TryGetValue(path, out bool ok)) return ok;
        ok = path.StartsWith(@"shell:appsfolder\", StringComparison.OrdinalIgnoreCase) || File.Exists(path);
        _recentExists[path] = ok;
        return ok;
    }

    /// <summary>
    /// 履歴のうち、登録されておらず起動中でもないアプリを最大 3 つ、Dock に出す。
    /// 起動して、そのアプリのウィンドウが出たら「起動中のアプリ」の側へ移る。
    /// </summary>
    private bool SyncRecentViews(Dictionary<string, List<WinInfo>> groups, HashSet<string> pinnedKeys)
    {
        var desired = new List<RecentAppEntry>();
        var desiredKeys = new List<string>();
        if (S.ShowRecentApps)
        {
            foreach (var r in S.RecentApps)
            {
                if (desired.Count >= MaxRecentShown) break;
                string key = WindowTracker.KeyForPath(r.Path);
                if (pinnedKeys.Contains(key) || groups.ContainsKey(key)) continue;
                if (!RecentAppExists(r.Path)) continue;
                desired.Add(r);
                desiredKeys.Add(key);
            }
        }

        bool changed = false;
        foreach (var v in _recentViews)
        {
            if (v.Removing || desiredKeys.Contains(v.AppKey)) continue;
            v.Removing = true;
            v.TargetGrow = 0;
            changed = true;
        }

        for (int i = 0; i < desired.Count; i++)
        {
            string key = desiredKeys[i];
            if (_recentViews.Any(v => v.AppKey == key && !v.Removing)) continue;
            var nv = CreateRecentView(desired[i], key);

            // 新しい順に並ぶよう、自分より古いものの手前に入れる
            int at = _recentViews.Count;
            for (int j = 0; j < _recentViews.Count; j++)
            {
                var o = _recentViews[j];
                if (o.Removing) continue;
                if (desiredKeys.IndexOf(o.AppKey) > i) { at = j; break; }
            }
            _recentViews.Insert(at, nv);
            changed = true;
        }
        return changed;
    }

    private DockItemView CreateRecentView(RecentAppEntry r, string key)
    {
        bool uwp = key.StartsWith("uwp:", StringComparison.Ordinal);
        var setting = new DockItemSetting
        {
            Path = r.Path,
            Name = !string.IsNullOrWhiteSpace(r.Name) ? r.Name : (uwp ? r.Path : GetAppName(r.Path)),
        };
        var v = new DockItemView
        {
            Setting = setting,
            Kind = DockItemKind.Recent,
            AppKey = key,
            ExePath = uwp ? "" : r.Path,
            IsExe = !uwp,
            IsApp = true,
        };
        BuildElement(v, IconLoader.Load(r.Path), null);
        v.Grow = 0;
        v.TargetGrow = 1;
        v.Dot.Visibility = Visibility.Hidden;
        return v;
    }

    private DockItemView EnsureMinimizedView(WinInfo info, WindowSnapshot? snap, bool hidden)
    {
        var existing = _minViews.FirstOrDefault(m => m.Hwnd == info.Hwnd && !m.Removing);
        if (existing != null) return existing;

        string iconPath = IconPathFor(info);
        var v = new DockItemView
        {
            Setting = new DockItemSetting { Path = iconPath, Name = info.Title },
            Kind = DockItemKind.Minimized,
            Hwnd = info.Hwnd,
            AppKey = info.Key,
            ExePath = info.ExePath,
            IsExe = info.Aumid == null,
            Windows = new List<WinInfo> { info },
        };
        BuildElement(v, IconLoader.Load(iconPath), snap?.Image);
        v.Grow = 0;
        v.TargetGrow = 1;
        v.Hidden = hidden;
        _minViews.Add(v);
        Recompose();
        return v;
    }

    private void PruneSnapshots(List<WinInfo> infos)
    {
        var live = new HashSet<IntPtr>(infos.Select(i => i.Hwnd));
        foreach (var k in _snaps.Keys.Where(k => !live.Contains(k)).ToList())
        {
            _snaps.Remove(k);
            _lastAttempt.Remove(k);
        }
        if (_snaps.Count > 10)
        {
            var keep = new HashSet<IntPtr>(_minViews.Select(m => m.Hwnd));
            foreach (var k in _snaps.Where(kv => !keep.Contains(kv.Key)).OrderBy(kv => kv.Value.Time)
                         .Take(_snaps.Count - 10).Select(kv => kv.Key).ToList())
                _snaps.Remove(k);
        }
    }

    /// <summary>前面のウィンドウの見た目を保存しておく(最小化の瞬間には取得できないため)。</summary>
    private void MaybeCaptureForeground(NativeMethods.POINT pt, DateTime now)
    {
        if (_capturing) return;
        // Dock 自身のウィンドウ(プレビュー・ファン・アニメーション・メニュー)が写り込まないように、表示中は撮らない
        if (_previewFor != null || _menuOpen || _animating.Count > 0 || FolderPopupOpen) return;
        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == _hwnd || NativeMethods.IsIconic(fg)) return;

        bool have = _snaps.TryGetValue(fg, out var sn);
        bool nearTitle = false;
        if (NativeMethods.GetWindowRect(fg, out var r))
        {
            int titleH = (int)(64 * VisualTreeHelper.GetDpi(this).DpiScaleY);
            nearTitle = pt.X >= r.Left && pt.X <= r.Right && pt.Y >= r.Top - 4 && pt.Y <= r.Top + titleH;
        }
        bool need = !have || (nearTitle && (now - sn!.Time).TotalMilliseconds > 700);
        if (!need) return;
        if (_lastAttempt.TryGetValue(fg, out var last) && (now - last).TotalMilliseconds < 700) return;
        if (!WindowTracker.TryGetInfo(fg, null, out _)) return;

        _lastAttempt[fg] = now;
        CaptureAsync(fg);
    }

    private async void CaptureAsync(IntPtr hwnd)
    {
        _capturing = true;
        try
        {
            // 画面からのコピー。ウィンドウに再描画を要求しないので、古い作りのソフトでも点滅しない
            var snap = await Task.Run(() => SnapshotService.Capture(hwnd, screenCopy: true));
            if (snap != null) _snaps[hwnd] = snap;
        }
        catch
        {
        }
        finally
        {
            _capturing = false;
        }
    }

    // ---- サムネイルプレビュー ----

    private PreviewWindow Preview
    {
        get
        {
            if (_preview == null)
            {
                _preview = new PreviewWindow();
                _preview.ActivateRequested += hwnd =>
                {
                    ClosePreview();
                    if (NativeMethods.IsIconic(hwnd)) RestoreMinimizedWindow(hwnd);
                    else ProcessHelper.ActivateWindow(hwnd);
                };
                _preview.CloseRequested += hwnd =>
                {
                    if (ProcessHelper.IsOutOfReach(hwnd)) return;   // 閉じられないので、サムネイルも残す
                    NativeMethods.PostMessage(hwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    if (!_preview!.RemoveCard(hwnd)) ClosePreview();
                    else _previewZone = Rect.Union(_previewZone, _preview.ScreenRect);
                };
            }
            return _preview;
        }
    }

    private void ClosePreview()
    {
        _previewFor = null;
        _previewOutside = DateTime.MaxValue;
        if (_preview != null && _preview.IsVisible) _preview.Hide();
        _dirty = true;
    }

    /// <returns>表示状態が変わって再描画が必要なら true</returns>
    private bool UpdatePreview(DockItemView? hv, NativeMethods.POINT pt, DateTime now)
    {
        bool blocked = !S.ShowPreview || _dragging || _pressed != null || _menuOpen || FolderPopupOpen
                       || _animating.Count > 0;   // 最小化・復元のアニメーション中は、ホバーのプレビューを出さない
        if (blocked)
        {
            if (_previewFor != null) { ClosePreview(); return true; }
            return false;
        }

        bool Eligible(DockItemView? v) =>
            v != null && !v.Removing && v.Kind != DockItemKind.Minimized && v.Windows.Count > 0;

        if (_previewFor != null)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var cursor = new Point(pt.X / dpi.DpiScaleX, pt.Y / dpi.DpiScaleY);

            // 別のアイコンへ移ったら少し待ってから切り替える
            if (Eligible(hv) && !ReferenceEquals(hv, _previewFor) && (now - _hoverSince).TotalMilliseconds > 250)
            {
                OpenPreview(hv!);
                return false;
            }

            bool keep = ReferenceEquals(hv, _previewFor) || _previewZone.Contains(cursor);
            if (keep)
            {
                _previewOutside = DateTime.MaxValue;
            }
            else if (_previewOutside == DateTime.MaxValue)
            {
                _previewOutside = now;
            }
            else if ((now - _previewOutside).TotalMilliseconds > 300)
            {
                ClosePreview();
                return true;
            }
            return false;
        }

        if (Eligible(hv) && (now - _hoverSince).TotalMilliseconds > 500)
            OpenPreview(hv!);
        return false;
    }

    private void OpenPreview(DockItemView hv)
    {
        try
        {
            if (!S.ShowPreview || _dragging || _menuOpen) return;

            // 最小化されていないウィンドウは DWM のライブサムネイルで表示する。
            // 最小化中のウィンドウは、保存してある画像があればそれを表示する
            var cards = new List<PreviewCard>();
            foreach (var w in hv.Windows.Take(8))
            {
                WindowSnapshot? snap = null;
                if (w.Minimized) _snaps.TryGetValue(w.Hwnd, out snap);
                bool live = !w.Minimized || snap == null;
                cards.Add(new PreviewCard(w.Hwnd, w.Title, snap?.Image, IconLoader.Load(IconPathFor(w)), w.Minimized, live));
            }
            if (cards.Count == 0) return;

            // アイコンの先端(画面端と反対側)を基準に表示する
            var c = ItemCenterScreenDip(hv);
            double half = S.IconSize * Math.Max(1, hv.CurScale) / 2;
            Point tip = Pos switch
            {
                DockPosition.Left => new Point(c.X + half, c.Y),
                DockPosition.Right => new Point(c.X - half, c.Y),
                DockPosition.Top => new Point(c.X, c.Y + half),
                _ => new Point(c.X, c.Y - half),
            };

            FontFamily? font = string.IsNullOrWhiteSpace(S.LabelFontFamily) ? null : new FontFamily(S.LabelFontFamily);
            Preview.Open(cards, tip, Pos, GetWorkAreaDip(out _), ThemeHelper.IsLight(), font, S.LabelFontSize);

            var iconRect = new Rect(c.X - half - 8, c.Y - half - 8, half * 2 + 16, half * 2 + 16);
            _previewZone = Rect.Union(Preview.ScreenRect, iconRect);
            _previewFor = hv;
            _previewOutside = DateTime.MaxValue;
            _dirty = true;
        }
        catch
        {
        }
    }

    // ---- ごみ箱 ----

    private static void OpenRecycleBin()
    {
        try { Process.Start(new ProcessStartInfo(RecycleBinHelper.ItemPath) { UseShellExecute = true })?.Dispose(); }
        catch { }
    }

    private async void EmptyRecycleBin()
    {
        IntPtr owner = _hwnd;

        // 確認ダイアログは Windows 標準のものだとダークモードにならないため、こちらで出す
        // (Windows の設定で確認を出さないことにしている場合は、出さない)
        if (!RecycleBinHelper.ConfirmDisabledInWindows())
        {
            long count = RecycleBinHelper.GetItemCount();
            string message = count == 1 ? "この項目を完全に削除しますか?"
                           : count > 1 ? $"これらの {count} 個の項目を完全に削除しますか?"
                           : "ごみ箱の項目をすべて完全に削除しますか?";
            var dlg = new ConfirmWindow("ごみ箱を空にする", message);
            if (dlg.ShowDialog() != true) return;
        }

        await Task.Run(() => RecycleBinHelper.Empty(owner, noConfirm: true));
        _lastRunningCheck = DateTime.MinValue; // アイコンをすぐ更新する
    }

    private void AddRecycleBin()
    {
        if (S.Items.Any(i => RecycleBinHelper.IsRecycleBin(i.Path))) return;
        S.Items.Add(new DockItemSetting { Path = RecycleBinHelper.ItemPath, Name = RecycleBinHelper.DisplayName });
        S.Save();
        RebuildItems();
    }

    // ---- 最小化の検出とアニメーション ----

    private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (eventType != NativeMethods.EVENT_SYSTEM_MINIMIZESTART || idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero) return;
        if (!S.AnimateMinimize && !S.ShowMinimizedWindows) return;
        try { OnWindowMinimizing(hwnd); } catch { }
    }

    /// <summary>標準(1.0 倍)の最小化アニメーションの長さ(ミリ秒)。復元はこの 85%。</summary>
    private const double GenieBaseMs = 450;

    private IGenieRenderer Genie => _genie ??= CreateGenie();

    private IGenieRenderer CreateGenie()
    {
#if USE_D3D_GENIE
        if (S.UseD3D)
        {
            try
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                return new GenieD3D(dpi.DpiScaleX, dpi.DpiScaleY);
            }
            catch
            {
                // Direct3D / DirectComposition が使えない環境では WPF 描画に切り替える
            }
        }
#endif
        return new GenieWindow();
    }

    private Rect ToDip(Rect px)
    {
        var d = VisualTreeHelper.GetDpi(this);
        return new Rect(px.X / d.DpiScaleX, px.Y / d.DpiScaleY, px.Width / d.DpiScaleX, px.Height / d.DpiScaleY);
    }

    private Point ItemCenterInWindow(DockItemView v)
    {
        double size = S.IconSize, m = S.BottomMargin;
        double half = size * Math.Max(0.3, v.CurScale) / 2;
        double along = v.CellLeft + v.CellWidth / 2;
        return Pos switch
        {
            DockPosition.Left => new Point(m + BottomPad + half, along),
            DockPosition.Right => new Point(_thick - m - BottomPad - half, along),
            DockPosition.Top => new Point(along, m + BottomPad + half),
            _ => new Point(along, _thick - m - BottomPad - half),
        };
    }

    private Point ItemCenterScreenDip(DockItemView v)
    {
        try
        {
            var sp = PointToScreen(ItemCenterInWindow(v));
            var d = VisualTreeHelper.GetDpi(this);
            return new Point(sp.X / d.DpiScaleX, sp.Y / d.DpiScaleY);
        }
        catch
        {
            return new Point();
        }
    }

    /// <summary>設定に合わせて、最小化の直前にフックする仕組みを入り切りする。</summary>
    private void UpdateMinimizeHook()
    {
        bool want = S.UseHookMinimize && S.AnimateMinimize;
        if (want && _minHook == null)
        {
            var hook = new GlobalMinimizeHook { Handler = OnHookMinimizing };
            if (hook.Start()) _minHook = hook;
            else AppLog.Write("minimize hook unavailable: " + hook.Error);
        }
        else if (!want && _minHook != null)
        {
            _minHook.Dispose();
            _minHook = null;
        }
    }

    /// <summary>
    /// フックから呼ばれる: ウィンドウが最小化される「直前」(ウィンドウはまだ画面に出ている)。
    /// この場で画像を取り、アニメーションの最初の 1 コマが画面に出てから戻る。戻ったあとに実際の最小化が行われる。
    /// </summary>
    private bool OnHookMinimizing(IntPtr hwnd)
    {
        if (!S.AnimateMinimize || hwnd == IntPtr.Zero || hwnd == _hwnd) return false;
        if (_animating.Contains(hwnd)) return true;               // Dock から最小化したとき: すでにアニメーション中
        if (NativeMethods.IsIconic(hwnd)) return false;
        if (!WindowTracker.TryGetInfo(hwnd, null, out var info)) return false;
        if (IsHiddenApp(info.Key)) return false;

        var now = DateTime.UtcNow;
        foreach (var k in _hookHandled.Where(kv => (now - kv.Value).TotalSeconds > 5).Select(kv => kv.Key).ToList())
            _hookHandled.Remove(k);

        // ウィンドウが前面にあるときは、いま画面にある見た目を撮る(画面からのコピーなので、相手のスレッドが待っていても取れる)。
        // Dock 自身のウィンドウが写り込みそうなときや、前面でないときは、これまでに撮ってある画像を使う
        WindowSnapshot? snap = null;
        bool fresh = false;
        bool overlays = _previewFor != null || _menuOpen || _animating.Count > 0 || FolderPopupOpen;
        if (!overlays && NativeMethods.GetForegroundWindow() == hwnd)
            snap = SnapshotService.Capture(hwnd, screenCopy: true);
        if (snap != null) { fresh = true; _snaps[hwnd] = snap; }
        else _snaps.TryGetValue(hwnd, out snap);
        if (snap == null) return false;                           // 画像がなければアニメーションできない

        _hookHandled[hwnd] = now;
        BeginMinimizeAnimation(hwnd, info, snap);
        if (_animating.Contains(hwnd)) NativeMethods.DwmFlush();  // 最初の 1 コマが画面に合成されるまで待つ
        AppLog.Write($"hook minimize hwnd={hwnd} fresh={fresh}");
        return true;
    }

    private void OnWindowMinimizing(IntPtr hwnd)
    {
        AppLog.Write($"MINIMIZESTART hwnd={hwnd} snap={_snaps.ContainsKey(hwnd)} animating={_animating.Contains(hwnd)}");
        // フックで最小化の直前にアニメーションを始めたウィンドウは、ここでは何もしない
        if (_hookHandled.Remove(hwnd, out var hookTime) && (DateTime.UtcNow - hookTime).TotalSeconds < 5) return;
        if (_animating.Contains(hwnd)) return; // Dock から最小化したときは、すでにアニメーション中
        if (!WindowTracker.TryGetInfo(hwnd, null, out var info)) return;
        _snaps.TryGetValue(hwnd, out var snap);
        BeginMinimizeAnimation(hwnd, info, snap);
    }

    /// <summary>最小化アニメーションを始める(最小化の検出後、または最小化の直前に呼ぶ)。</summary>
    private void BeginMinimizeAnimation(IntPtr hwnd, WinInfo info, WindowSnapshot? snap)
    {
        if (IsHiddenApp(info.Key)) return; // Dock に表示しないアプリは、アニメーションも最小化アイコンも出さない
        var appView = _items.FirstOrDefault(v => v.Kind != DockItemKind.Minimized && v.AppKey == info.Key && !v.Removing);
        bool animate = S.AnimateMinimize && snap != null && _hwnd != IntPtr.Zero && IsVisible
                       && (S.ShowMinimizedWindows || appView != null);

        DockItemView? target = null;
        DockItemView? minView = null;
        bool playing = false;

        if (animate)
        {
            // ウィンドウが消えてからアニメーションが出るまでの空白を短くするため、
            // 最小化アイコンの準備より先にアニメーションの画像を出す
            _animating.Add(hwnd);
            Rect from = ToDip(snap!.RectPx);
            playing = Genie.Play(snap.Image, from,
                () =>
                {
                    var t = target ?? appView;
                    return t != null ? ItemCenterScreenDip(t) : new Point();
                },
                Pos, false, GenieBaseMs / S.GenieSpeed,
                () =>
                {
                    _animating.Remove(hwnd);
                    if (minView != null) minView.Hidden = false;
                });
            if (!playing) _animating.Remove(hwnd);
        }

        if (S.ShowMinimizedWindows)
        {
            minView = EnsureMinimizedView(info, snap, playing);
            target = minView;
        }
        // アニメーションを再生するときだけ、吸い込み先が見えるよう Dock を一時的に表示する。
        // トレイ常駐・最小化状態で起動したアプリ(スナップショットが無く、アニメーションも再生しない)では、
        // 「自動的に隠す」の Dock を表示させず、隠れたままにする
        if (playing)
        {
            _forceShowUntil = DateTime.UtcNow.AddMilliseconds(1500);
            _autoHidden = false;
        }

        if (!playing && minView != null) minView.Hidden = false;
        AppLog.Write($"minimize hwnd={hwnd} snap={(snap != null)} animate={animate} playing={playing}");
    }

    /// <summary>ウィンドウが属するアプリの Dock アイコン(最小化ウィンドウの置き場所を除く)。</summary>
    private DockItemView? FindAppViewForWindow(IntPtr hwnd)
    {
        string? key = _lastInfos?.FirstOrDefault(w => w.Hwnd == hwnd)?.Key;
        if (key == null && WindowTracker.TryGetInfo(hwnd, null, out var info)) key = info.Key;
        if (key == null) return null;
        return _items.FirstOrDefault(v => v.Kind != DockItemKind.Minimized && v.AppKey == key && !v.Removing);
    }

    private void RestoreMinimizedWindow(IntPtr hwnd)
    {
        if (_animating.Contains(hwnd)) return;
        // 戻せないウィンドウは、アニメーションを再生せず、最小化アイコンも残す
        if (ProcessHelper.IsOutOfReach(hwnd) && !ProcessHelper.IsTaskManager(hwnd))
        {
            AppLog.Write($"restore blocked (elevated) hwnd={hwnd}");
            return;
        }

        // 「最小化したウィンドウを Dock に表示する」がオフのときは、置き場所が無いので、そのアプリのアイコンへ戻す
        var view = _minViews.FirstOrDefault(m => m.Hwnd == hwnd && !m.Removing);
        DockItemView? target = view ?? FindAppViewForWindow(hwnd);

        if (S.AnimateMinimize && target != null && _snaps.TryGetValue(hwnd, out var snap) && IsVisible)
        {
            _animating.Add(hwnd);
            if (view != null) view.Hidden = true;
            Rect to = ToDip(SnapshotService.RestoreRectPx(hwnd, snap));
            bool ok = Genie.Play(snap.Image, to, () => ItemCenterScreenDip(target), Pos, true, GenieBaseMs * 0.85 / S.GenieSpeed, () =>
            {
                _animating.Remove(hwnd);
                DoRestore(hwnd);
                if (view != null)
                {
                    view.Removing = true;
                    view.TargetGrow = 0;
                }
            });
            if (ok) return;
            _animating.Remove(hwnd);
            if (view != null) view.Hidden = false;
        }

        DoRestore(hwnd);
        if (view != null) { view.Removing = true; view.TargetGrow = 0; }
    }

    private static void DoRestore(IntPtr hwnd)
    {
        // 管理者権限のウィンドウは、ActivateWindow の中の別の方法で戻す
        if (!ProcessHelper.IsOutOfReach(hwnd)) NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
        ProcessHelper.ActivateWindow(hwnd);
    }

    /// <summary>メニューの「最小化」: 見た目を保存してから最小化する(以降は最小化の検出側がアニメーションを行う)。</summary>
    private void MinimizeWindow(IntPtr hwnd)
    {
        if (NativeMethods.IsIconic(hwnd)) return;
        // 最小化できないウィンドウに、アニメーションだけを再生しない
        if (ProcessHelper.IsOutOfReach(hwnd))
        {
            AppLog.Write($"minimize blocked (elevated) hwnd={hwnd}");
            return;
        }
        // 前面のウィンドウは画面からコピー。前面でないウィンドウだけは、他のウィンドウが重なっていても撮れる
        // PrintWindow を最小化の直前に 1 回だけ使う(最小化されて見えなくなるので再描画は目立たない)
        var snap = SnapshotService.Capture(hwnd, screenCopy: hwnd == NativeMethods.GetForegroundWindow());
        if (snap != null) _snaps[hwnd] = snap;

        // 先にアニメーション用の画像を重ねてから最小化する(ウィンドウが消える一瞬の空白をなくす)
        if (S.AnimateMinimize && snap != null && IsVisible && WindowTracker.TryGetInfo(hwnd, null, out var info))
        {
            BeginMinimizeAnimation(hwnd, info, snap);
            if (_animating.Contains(hwnd))
            {
                // 最小化は別のスレッドで行う。UI スレッドで ShowWindow を待ったり眠ったりすると、その間は
                // 吸い込み先(Dock のアイコン)の位置の更新も Dock の動きも止まり、再生は時間で進むので、
                // 終わったあとに一気に飛んで画面が暴れる(アニメーションが速いほどひどくなる)。
                // 最初の 1 コマが画面に合成されるのを待ってから、最小化する
                Task.Run(() =>
                {
                    try
                    {
                        NativeMethods.DwmFlush();
                        Thread.Sleep(16);
                        NativeMethods.ShowWindow(hwnd, NativeMethods.SW_MINIMIZE);
                    }
                    catch
                    {
                    }
                });
                return;
            }
        }
        NativeMethods.ShowWindow(hwnd, NativeMethods.SW_MINIMIZE);
    }

    private static void CloseWindows(IEnumerable<WinInfo> wins)
    {
        foreach (var w in wins) NativeMethods.PostMessage(w.Hwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    }

    // ------------------------------------------------------------ マウス操作(クリック・ドラッグ)

    private void Item_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (TrayMouse(sender, e, (t, i) => t.LeftDown(i, e.ClickCount == 2))) return;
        if (sender is not FrameworkElement fe || fe.Tag is not DockItemView v) return;
        _pressed = v;
        _pressPoint = e.GetPosition(Root);
        _dragging = false;
        _willRemove = false;
        fe.CaptureMouse();
        e.Handled = true;
    }

    private void Item_MouseMove(object sender, MouseEventArgs e)
    {
        if (TrayMouse(sender, e, (t, i) => t.MouseMove(i))) return;
        if (_pressed == null || e.LeftButton != MouseButtonState.Pressed) return;
        if (_pressed.Kind != DockItemKind.Pinned) return; // 並べ替えは登録項目のみ
        var p = e.GetPosition(Root);
        if (!_dragging)
        {
            if (Math.Abs(p.X - _pressPoint.X) < 6 && Math.Abs(p.Y - _pressPoint.Y) < 6) return;
            _dragging = true;
            _hoverIndex = -1;
            Panel.SetZIndex(_pressed.Element, 100);
        }
        _dragPoint = p;
        _willRemove = DepthOf(p) > S.BottomMargin + _barH + 40;
        _pressed.Element.Opacity = _willRemove ? 0.4 : 0.85;

        int idx = 0;
        foreach (var o in _pinnedViews)
        {
            if (o == _pressed || o.PinGroup != _pressed.PinGroup) continue; // 並べ替えは同じ種類(アプリ / フォルダー / ファイル)の中だけ
            if (o.CellLeft + o.CellWidth / 2 < AlongOf(p)) idx++;
        }
        _dragInsertIndex = idx;
        _dirty = true;
    }

    private void Item_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (TrayMouse(sender, e, (t, i) => t.LeftUp(i))) return;
        if (_pressed == null) return;
        var v = _pressed;
        bool dragged = _dragging, remove = _willRemove;
        int idx = _dragInsertIndex;
        _pressed = null;
        _dragging = false;
        _willRemove = false;
        ((FrameworkElement)sender).ReleaseMouseCapture();
        v.Element.Opacity = 1;
        Panel.SetZIndex(v.Element, 0);
        e.Handled = true;

        if (!dragged)
        {
            OnItemClick(v);
        }
        else if (remove)
        {
            S.Items.Remove(v.Setting);
            S.Save();
            RebuildItems();
        }
        else
        {
            // idx は「同じ種類の項目の中での位置」。登録項目全体の並び(S.Items)へ直す
            var group = _pinnedViews.Where(o => o != v && o.PinGroup == v.PinGroup).ToList();
            int at = Math.Clamp(idx, 0, group.Count);
            _pinnedViews.Remove(v);
            S.Items.Remove(v.Setting);
            int pi, si;
            if (at < group.Count)
            {
                pi = _pinnedViews.IndexOf(group[at]);
                si = S.Items.IndexOf(group[at].Setting);
            }
            else if (group.Count > 0)
            {
                pi = _pinnedViews.IndexOf(group[^1]) + 1;
                si = S.Items.IndexOf(group[^1].Setting) + 1;
            }
            else
            {
                pi = _pinnedViews.Count;
                si = S.Items.Count;
            }
            _pinnedViews.Insert(Math.Clamp(pi, 0, _pinnedViews.Count), v);
            S.Items.Insert(Math.Clamp(si, 0, S.Items.Count), v.Setting);
            Recompose();
            S.Save();
        }
        _dirty = true;
    }

    private void Item_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_pressed == null) return;
        _pressed.Element.Opacity = 1;
        Panel.SetZIndex(_pressed.Element, 0);
        _pressed = null;
        _dragging = false;
        _willRemove = false;
        _dirty = true;
    }

    // ------------------------------------------------------------ コンテキストメニュー

    private static MenuItem MI(string header, Action action)
    {
        var m = new MenuItem { Header = header.Replace("_", "__") };
        m.Click += (_, _) => action();
        return m;
    }

    private void AddWindowList(ContextMenu menu, DockItemView v)
    {
        if (v.Windows.Count == 0) return;
        foreach (var w in v.Windows.Take(10))
        {
            string title = string.IsNullOrWhiteSpace(w.Title) ? "(無題)" : w.Title;
            if (title.Length > 40) title = title.Substring(0, 40) + "…";
            var info = w;
            menu.Items.Add(MI((w.Minimized ? "(最小化) " : "") + title, () => ActivateWindowInfo(info)));
        }
        menu.Items.Add(new Separator());
    }

    /// <summary>起動中・最近使ったアプリのアイコンを、Dock に登録する。</summary>
    private void AddItemToDock(DockItemView v)
    {
        if (S.Items.Any(i => string.Equals(i.Path, v.Setting.Path, StringComparison.OrdinalIgnoreCase))) return;
        S.Items.Add(new DockItemSetting { Path = v.Setting.Path, Name = v.Setting.Name });
        S.Save();
        RebuildItems();
    }

    private void Item_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (TrayMouse(sender, e, (t, i) => { ClosePreview(); t.RightClick(i); })) return;
        if (sender is not FrameworkElement fe || fe.Tag is not DockItemView v) return;
        e.Handled = true;
        if (v.Removing) return;
        if (v.Kind == DockItemKind.TrayOverflow)
        {
            ShowOverflowMenu();
            return;
        }

        var menu = new ContextMenu();
        switch (v.Kind)
        {
            case DockItemKind.Minimized:
                menu.Items.Add(MI("元に戻す", () => RestoreMinimizedWindow(v.Hwnd)));
                menu.Items.Add(MI("ウィンドウを閉じる", () => CloseWindows(v.Windows)));
                break;

            case DockItemKind.Running:
                AddWindowList(menu, v);
                menu.Items.Add(MI("最小化", () => { foreach (var w in v.Windows.Where(w => !w.Minimized).ToList()) MinimizeWindow(w.Hwnd); }));
                menu.Items.Add(MI("ウィンドウを閉じる", () => CloseWindows(v.Windows)));
                menu.Items.Add(new Separator());
                menu.Items.Add(MI("Dock に追加", () => AddItemToDock(v)));
                menu.Items.Add(MI("Dock に表示しない", () => HideAppFromDock(v)));
                break;

            case DockItemKind.Recent:
                menu.Items.Add(MI("開く", () => OnItemClick(v)));
                if (v.IsExe && File.Exists(v.Setting.Path))
                {
                    menu.Items.Add(MI("管理者として実行", () => StartProcess(v.Setting, true)));
                    menu.Items.Add(MI("ファイルの場所を開く", () =>
                    {
                        try { Process.Start("explorer.exe", $"/select,\"{v.Setting.Path}\""); } catch { }
                    }));
                }
                menu.Items.Add(new Separator());
                menu.Items.Add(MI("Dock に追加", () => AddItemToDock(v)));
                menu.Items.Add(MI("Dock に表示しない", () => HideAppFromDock(v)));
                menu.Items.Add(MI("履歴から削除", () =>
                {
                    S.RecentApps.RemoveAll(r => string.Equals(r.Path, v.Setting.Path, StringComparison.OrdinalIgnoreCase));
                    S.Save();
                    if (_lastInfos != null) ApplyWindowInfos(_lastInfos);
                }));
                break;

            default:
                if (v.IsRecycleBin)
                {
                    menu.Items.Add(MI("開く", OpenRecycleBin));
                    var emptyItem = MI("ごみ箱を空にする", EmptyRecycleBin);
                    emptyItem.IsEnabled = RecycleBinHelper.GetItemCount() != 0;
                    menu.Items.Add(emptyItem);
                }
                else
                {
                    AddWindowList(menu, v);
                    if (v.IsFolder) menu.Items.Add(MI("エクスプローラーで開く", () => StartProcess(v.Setting, false)));
                    else menu.Items.Add(MI("開く", () => OnItemClick(v)));
                    if (v.Windows.Any(w => !w.Minimized))
                        menu.Items.Add(MI("最小化", () => { foreach (var w in v.Windows.Where(w => !w.Minimized).ToList()) MinimizeWindow(w.Hwnd); }));
                    if (File.Exists(v.Setting.Path))
                        menu.Items.Add(MI("管理者として実行", () => StartProcess(v.Setting, true)));
                    menu.Items.Add(MI("ファイルの場所を開く", () =>
                    {
                        try { Process.Start("explorer.exe", $"/select,\"{v.Setting.Path}\""); } catch { }
                    }));
                    if (v.Windows.Count > 0)
                        menu.Items.Add(MI("ウィンドウを閉じる", () => CloseWindows(v.Windows)));
                }
                menu.Items.Add(new Separator());
                menu.Items.Add(MI("Dock から削除", () =>
                {
                    S.Items.Remove(v.Setting);
                    S.Save();
                    RebuildItems();
                }));
                menu.Items.Add(new Separator());
                menu.Items.Add(MI("設定", () => App.Current.OpenItemSettings(v.Setting)));
                if (v.IsRecycleBin)
                {
                    menu.Items.Add(new Separator());
                    // Windows キー + D。メニューが閉じた後に送る
                    menu.Items.Add(MI("デスクトップ", () => Dispatcher.BeginInvoke(() => SendWinKey('D'), System.Windows.Threading.DispatcherPriority.Background)));
                }
                if (IsExplorerItem(v)) AddStartItems(menu);
                ShowMenu(menu);
                return;
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(MI("設定...", () => App.Current.OpenSettings()));
        if (IsExplorerItem(v)) AddStartItems(menu);
        ShowMenu(menu);
    }

    private void Bar_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var menu = new ContextMenu();
        if (!S.Items.Any(i => RecycleBinHelper.IsRecycleBin(i.Path)))
        {
            menu.Items.Add(MI("ごみ箱を Dock に追加", AddRecycleBin));
            menu.Items.Add(new Separator());
        }
        menu.Items.Add(MI("設定...", () => App.Current.OpenSettings()));
        var hideTaskbar = MI("タスクバーを非表示にする", () =>
        {
            S.HideTaskbar = !S.HideTaskbar;
            S.Save();
            TaskbarHider.Apply(S.HideTaskbar);
        });
        hideTaskbar.IsCheckable = true;   // これがないとチェックが表示されない
        hideTaskbar.IsChecked = S.HideTaskbar;
        menu.Items.Add(hideTaskbar);
        menu.Items.Add(new Separator());
        menu.Items.Add(MI("終了", () => App.Current.Quit()));
        ShowMenu(menu);
    }

    private void ShowMenu(ContextMenu menu)
    {
        menu.Placement = PlacementMode.MousePoint;
        menu.PlacementTarget = this;
        menu.Opened += (_, _) => _menuOpen = true;
        menu.Closed += (_, _) => { _menuOpen = false; _dirty = true; };
        _menuOpen = true;
        menu.IsOpen = true;
    }

    // ------------------------------------------------------------ ファイルのドロップで追加

    private static bool IsAppFile(string path) =>
        path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// ドロップ位置にある対象(アイコンの中央付近)。ごみ箱ならファイルを削除し、アプリならそのアプリで開く。
    /// 両端・隙間は追加の位置指定として扱う。
    /// </summary>
    private DockItemView? FindDropTarget(Point p, bool allowApps)
    {
        double u = AlongOf(p);
        foreach (var v in _items)
        {
            if (v.Kind is DockItemKind.Tray or DockItemKind.TrayOverflow) continue;
            if (v.Removing || v.Kind == DockItemKind.Minimized) continue;
            bool ok = v.IsRecycleBin || (allowApps && !v.IsFolder && v.IsExe);
            if (!ok) continue;
            double inset = v.CellWidth * 0.2;
            if (u >= v.CellLeft + inset && u <= v.CellLeft + v.CellWidth - inset) return v;
        }
        return null;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        bool files = e.Data.GetDataPresent(DataFormats.FileDrop);
        DockItemView? target = null;
        if (files && e.Data.GetData(DataFormats.FileDrop) is string[] list && list.Length > 0)
            target = FindDropTarget(e.GetPosition(Root), allowApps: !list.All(IsAppFile));

        if (!ReferenceEquals(target, _dropTarget))
        {
            _dropTarget = target;
            _dirty = true;
        }
        e.Effects = !files ? DragDropEffects.None
                  : target == null ? DragDropEffects.Link
                  : target.IsRecycleBin ? DragDropEffects.Move
                  : DragDropEffects.Copy;
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        if (_dropTarget != null)
        {
            _dropTarget = null;
            _dirty = true;
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        var target = _dropTarget;
        _dropTarget = null;
        _dirty = true;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        e.Handled = true;

        if (target != null)
        {
            // ごみ箱の上: ファイルをごみ箱へ移動(確認の有無は Windows の設定に従う)
            if (target.IsRecycleBin)
            {
                RecycleBinHelper.DeleteToRecycleBin(files, _hwnd);
                _lastRunningCheck = DateTime.MinValue; // アイコンをすぐ更新する
                return;
            }
            // アプリのアイコンの上: そのアプリでファイルを開く
            OpenFilesWith(target, files);
            return;
        }

        // それ以外(アイコンの間・端、または .exe / .lnk のみ)は Dock に追加する
        // 登録項目は種類(アプリ / フォルダー / ファイル)ごとに並ぶので、ドロップ位置より右にある、同じ種類の項目の手前に入れる
        double x = AlongOf(e.GetPosition(Root));
        bool added = false;
        foreach (var f in files)
        {
            if (S.Items.Any(i => string.Equals(i.Path, f, StringComparison.OrdinalIgnoreCase))) continue;

            int g = PinGroupOfPath(f);
            var same = _items.Where(v => v.Kind == DockItemKind.Pinned && v.PinGroup == g).ToList();
            var anchor = same.FirstOrDefault(v => v.CellLeft + v.CellWidth / 2 >= x);
            int index = S.Items.Count;
            if (anchor != null) index = S.Items.IndexOf(anchor.Setting);
            else if (same.Count > 0) index = S.Items.IndexOf(same[^1].Setting) + 1;
            if (index < 0) index = S.Items.Count;

            S.Items.Insert(Math.Min(index, S.Items.Count), new DockItemSetting { Path = f });
            added = true;
        }
        if (added)
        {
            S.Save();
            RebuildItems();
        }
    }
}
