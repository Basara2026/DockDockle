using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DockDockle;

// システムトレイアイコンの表示と操作
public partial class MainWindow
{
    private readonly List<DockItemView> _trayViews = new();
    private TrayIconService? _trayService;
    private DateTime _lastTraySync = DateTime.MinValue;
    private DockItemView? _overflowView;   // 非表示のアイコンをまとめた項目
    private TrayClicker? _trayClicker;

    private void UpdateTrayService()
    {
        if (S.ShowTrayIcons && _trayService == null)
        {
            _trayService = new TrayIconService();
            try
            {
                if (!_trayService.Start()) StopTrayService();
            }
            catch (Exception ex)
            {
                AppLog.Write("tray: start failed: " + ex.Message);
                StopTrayService();
            }
        }
        else if (!S.ShowTrayIcons)
        {
            StopTrayService();
        }
    }

    private void StopTrayService()
    {
        _trayService?.Dispose();
        _trayService = null;
    }

    private void SyncTray(DateTime now)
    {
        if ((now - _lastTraySync).TotalMilliseconds < 100) return;
        _lastTraySync = now;
        var icons = _trayService?.Visible() ?? new List<TrayIconInfo>();
        bool changed = false;

        foreach (var v in _trayViews)
        {
            var info = icons.FirstOrDefault(i => i.Key == v.Tray!.Key);
            if (info == null)
            {
                if (!v.Removing)
                {
                    v.Removing = true;
                    v.TargetGrow = 0;
                    changed = true;
                }
                continue;
            }
            v.Tray = info;
            if (v.Removing)
            {
                v.Removing = false;
                v.TargetGrow = 1;
                changed = true;
            }
            ShowTrayImage(v, info);
            if (v.Setting.Name != info.Name)
            {
                v.Setting.Name = info.Name;
                _dirty = true;
            }
        }

        foreach (var info in icons)
        {
            if (_trayViews.Any(v => v.Tray!.Key == info.Key)) continue;
            _trayViews.Add(CreateTrayView(info));
            changed = true;
        }

        bool hasHidden = _trayService != null && _trayService.Hidden().Count > 0;
        if (hasHidden && _overflowView == null)
        {
            _overflowView = CreateOverflowView();
            changed = true;
        }
        else if (!hasHidden && _overflowView != null)
        {
            Root.Children.Remove(_overflowView.Element);
            _overflowView = null;
            changed = true;
        }

        if (changed) Recompose();
    }

    private DockItemView CreateOverflowView()
    {
        var v = new DockItemView
        {
            Setting = new DockItemSetting { Name = "非表示のアイコン" },
            Kind = DockItemKind.TrayOverflow,
        };
        var icon = TrayImages.Overflow(Pos);
        BuildElement(v, icon, null);
        v.NormalIcon = icon;
        v.Grow = 0;
        v.TargetGrow = 1;
        return v;
    }

    /// <summary>非表示のアイコンを、ファン・グリッド・リストで表示する。</summary>
    private void OpenTrayOverflow(DockItemView v)
    {
        if (_trayService == null) return;
        var icons = _trayService.Hidden();
        if (icons.Count == 0) return;

        var mode = S.TrayOverflowMode;
        if (mode is not (FolderViewMode.Fan or FolderViewMode.Grid or FolderViewMode.List))
            mode = icons.Count <= 10 ? FolderViewMode.Fan : FolderViewMode.Grid;

        _trayClicker?.Cancel();
        _fan?.Dismiss();
        _popup?.Dismiss();

        var clicker = _trayClicker = new TrayClicker(_trayService, () =>
        {
            _fan?.Dismiss();
            _popup?.Dismiss();
        });
        FontFamily? font = string.IsNullOrWhiteSpace(S.TrayTipFontFamily) ? null : new FontFamily(S.TrayTipFontFamily);
        var area = GetWorkAreaDip(out var areaPx);
        var req = new FanRequest
        {
            Tray = icons.Select(i => new TrayEntry(
                i.Name,
                i.Key,
                TrayIconImages.Resolve(i) is var (image, replaced) && replaced ? image : TrayImages.Pad(i.Icon!))).ToList(),
            OnTray = clicker.Button,
            FolderIcon = v.NormalIcon!,
            Origin = ItemCenterScreenDip(v),
            IconExtent = S.IconSize * v.CurScale / 2,
            Pos = Pos,
            IconSize = S.IconSize,
            Area = area,
            AreaPx = areaPx,
            Font = font,
            FontSize = S.TrayTipFontSize,
            Light = ThemeHelper.IsLight(),
        };

        if (mode == FolderViewMode.Fan)
        {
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
        }
        else
        {
            _popup = new FolderPopupWindow();
            _popup.Dismissed += OnFanDismissed;
        }
        _fanFor = v;
        _forceShowUntil = DateTime.MaxValue;
        _autoHidden = false;
        if (mode == FolderViewMode.Fan) _fan!.Open(req);
        else _popup!.Open(req, mode == FolderViewMode.Grid);
    }

    private void ShowOverflowMenu()
    {
        var menu = new ContextMenu();
        var view = new MenuItem { Header = "表示方法" };
        foreach (var (header, mode) in new[]
        {
            ("自動", FolderViewMode.Auto), ("ファン", FolderViewMode.Fan),
            ("グリッド", FolderViewMode.Grid), ("リスト", FolderViewMode.List),
        })
        {
            var item = MI(header, () =>
            {
                S.TrayOverflowMode = mode;
                S.Save();
            });
            item.IsCheckable = true;
            item.IsChecked = S.TrayOverflowMode == mode;
            view.Items.Add(item);
        }
        menu.Items.Add(view);
        ShowMenu(menu);
    }

    private void ShowTrayImage(DockItemView v, TrayIconInfo info)
    {
        if (v.MainImage == null) return;
        var (image, replaced) = TrayIconImages.Resolve(info);
        // 元の画像は小さい(16〜32px)ので、ぼけが目立たないよう少し小さく置く
        double size = S.IconSize * (replaced ? 1.0 : 0.62);
        if (!ReferenceEquals(v.MainImage.Source, image)) v.MainImage.Source = image;
        if (v.MainImage.Width != size) v.MainImage.Width = v.MainImage.Height = size;
    }

    private DockItemView CreateTrayView(TrayIconInfo info)
    {
        var v = new DockItemView
        {
            Setting = new DockItemSetting { Name = info.Name },
            Kind = DockItemKind.Tray,
            Tray = info,
        };
        BuildElement(v, info.Icon!, null);
        ShowTrayImage(v, info);
        v.Grow = 0;
        v.TargetGrow = 1;
        return v;
    }

    /// <summary>トレイアイコンの操作なら処理して true。</summary>
    private bool TrayMouse(object sender, MouseEventArgs e, Action<TrayIconService, TrayIconInfo> action)
    {
        if ((sender as FrameworkElement)?.Tag is not DockItemView { Kind: DockItemKind.Tray, Tray: { } info }) return false;
        if (_trayService != null) action(_trayService, info);
        e.Handled = true;
        return true;
    }
}
