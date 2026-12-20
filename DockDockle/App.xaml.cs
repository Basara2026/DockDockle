using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;

namespace DockDockle;

public partial class App : Application
{
    public static AppSettings Settings { get; private set; } = new();
    public static new App Current => (App)Application.Current;

    private Mutex? _mutex;
    private TrayIcon? _tray;
    private MainWindow? _main;
    private SettingsWindow? _settings;
    private Window? _menuHost;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _mutex = new Mutex(true, @"Local\DockDockle_8E5F0B6A_SingleInstance", out bool created);
        if (!created)
        {
            _mutex.Dispose();
            _mutex = null;
            Shutdown();
            return;
        }

        Settings = AppSettings.Load();
        UpdateSystemAnimation();

        // トレイメニューを開くための不可視ホスト
        _menuHost = new Window
        {
            Width = 1,
            Height = 1,
            Left = -32000,
            Top = -32000,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        _menuHost.Show();

        _main = new MainWindow();
        _main.Show();

        _tray = new TrayIcon("DockDockle");
        _tray.RightClick += ShowTrayMenu;
        _tray.LeftClick += OpenSettings;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_animDisabled) SetSystemMinAnimation(_origMinAnim);
        _tray?.Dispose();
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
        base.OnExit(e);
    }

    public void ApplyToDock()
    {
        UpdateSystemAnimation();
        _main?.ApplySettings();
    }

    // Windows 標準の最小化アニメーションは DockDockle 実行中のみ止める(ログオフまでの一時設定で、終了時に元へ戻す)
    private bool _animDisabled;
    private int _origMinAnim = 1;

    private static bool TryGetSystemMinAnimation(out int value)
    {
        var info = new NativeMethods.ANIMATIONINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.ANIMATIONINFO>() };
        bool ok = NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETANIMATION, info.cbSize, ref info, 0);
        value = info.iMinAnimate;
        return ok;
    }

    private static void SetSystemMinAnimation(int value)
    {
        var info = new NativeMethods.ANIMATIONINFO
        {
            cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.ANIMATIONINFO>(),
            iMinAnimate = value,
        };
        NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETANIMATION, info.cbSize, ref info, NativeMethods.SPIF_SENDCHANGE);
    }

    private void UpdateSystemAnimation()
    {
        bool want = Settings.AnimateMinimize;
        if (want && !_animDisabled)
        {
            if (TryGetSystemMinAnimation(out int cur))
            {
                _origMinAnim = cur;
                if (cur != 0) SetSystemMinAnimation(0);
                _animDisabled = true;
            }
        }
        else if (!want && _animDisabled)
        {
            SetSystemMinAnimation(_origMinAnim);
            _animDisabled = false;
        }
    }

    public void OpenSettings()
    {
        if (_settings != null)
        {
            _settings.Activate();
            return;
        }
        _settings = new SettingsWindow();
        _settings.Closed += (_, _) => _settings = null;
        _settings.Show();
        _settings.Activate();
    }

    private readonly Dictionary<DockItemSetting, ItemSettingsWindow> _itemSettings = new();

    /// <summary>登録アイコン 1 つ分の個別設定画面を開く。</summary>
    public void OpenItemSettings(DockItemSetting item)
    {
        if (_itemSettings.TryGetValue(item, out var existing))
        {
            existing.Activate();
            return;
        }
        var w = new ItemSettingsWindow(item);
        _itemSettings[item] = w;
        w.Closed += (_, _) => _itemSettings.Remove(item);
        w.Show();
        w.Activate();
    }

    public void Quit() => Shutdown();

    private void ShowTrayMenu()
    {
        var menu = new ContextMenu();

        var startup = new MenuItem { Header = "スタートアップ", IsCheckable = true, IsChecked = StartupHelper.IsEnabled };
        startup.Click += (_, _) => StartupHelper.SetEnabled(startup.IsChecked);
        menu.Items.Add(startup);
        menu.Items.Add(new Separator());

        var settings = new MenuItem { Header = "設定" };
        settings.Click += (_, _) => OpenSettings();
        menu.Items.Add(settings);
        menu.Items.Add(new Separator());

        var exit = new MenuItem { Header = "終了" };
        exit.Click += (_, _) => Quit();
        menu.Items.Add(exit);

        if (_menuHost != null)
        {
            menu.PlacementTarget = _menuHost;
            NativeMethods.SetForegroundWindow(new WindowInteropHelper(_menuHost).Handle);
        }
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }
}
