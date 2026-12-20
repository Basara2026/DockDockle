using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;

namespace DockDockle;

public partial class SettingsWindow : Window
{
    private static AppSettings S => App.Settings;

    private bool _loading = true;
    private bool _dirty;
    /// <summary>編集中の「Dock に表示しないアプリ」(適用するまで設定には反映しない)</summary>
    private readonly List<string> _hidden = new(S.HiddenApps);

    public SettingsWindow()
    {
        InitializeComponent();
        VersionText.Text = $"DockDockle Version {AppVersion.VersionNumber}";
        RestoreSavedBounds();

        var fonts = new List<string> { "(既定)" };
        fonts.AddRange(Fonts.SystemFontFamilies.Select(f => f.Source).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase));
        FontCombo.ItemsSource = fonts;
        int fi = string.IsNullOrWhiteSpace(S.LabelFontFamily)
            ? 0
            : fonts.FindIndex(n => string.Equals(n, S.LabelFontFamily, StringComparison.OrdinalIgnoreCase));
        FontCombo.SelectedIndex = fi < 0 ? 0 : fi;

        PositionCombo.SelectedIndex = (int)S.Position;
        IconSizeSlider.Value = S.IconSize;
        ScaleSlider.Value = S.MaxScale;
        MarginSlider.Value = S.BottomMargin;
        LabelSizeSlider.Value = S.LabelFontSize;
        AnimSlider.Value = Math.Clamp(Math.Round(S.GenieSpeed, 1), 0.3, 3.0);
        RecycleBinCheck.IsChecked = S.Items.Any(i => RecycleBinHelper.IsRecycleBin(i.Path));
        RunningAppsCheck.IsChecked = S.ShowRunningApps;
        RecentAppsCheck.IsChecked = S.ShowRecentApps;
        MinimizedCheck.IsChecked = S.ShowMinimizedWindows;
        AnimateCheck.IsChecked = S.AnimateMinimize;
        D3DGenieCheck.IsChecked = S.UseD3DGenie;
        HookCheck.IsChecked = S.UseHookMinimize;
        D3DFanCheck.IsChecked = S.UseD3DFan;
        ClickMinimizeCheck.IsChecked = S.ClickMinimize;
        PreviewCheck.IsChecked = S.ShowPreview;
        AutoHideCheck.IsChecked = S.AutoHide;
        AvoidOverlapCheck.IsChecked = S.AvoidWindowOverlap;
        LabelCheck.IsChecked = S.ShowLabels;
        IndicatorCheck.IsChecked = S.ShowRunningIndicator;
        FullScreenCheck.IsChecked = S.HideInFullScreen;
        UpdateTexts();
        RefreshHiddenList();
        BgLightBox.Text = S.BackgroundImageLight ?? "";
        BgDarkBox.Text = S.BackgroundImageDark ?? "";
        SepLightBox.Text = S.SeparatorImageLight ?? "";
        SepDarkBox.Text = S.SeparatorImageDark ?? "";
        DotBox.Text = S.DotImage ?? "";

        _loading = false;
        Closing += (_, _) => SaveBounds();
    }

    // ---- 位置とサイズの記憶 ----

    private void RestoreSavedBounds()
    {
        if (S.SettingsWindowLeft is not double l || S.SettingsWindowTop is not double t
            || S.SettingsWindowWidth is not double w || S.SettingsWindowHeight is not double h)
            return;
        w = Math.Max(w, MinWidth);
        h = Math.Max(h, 200);

        // 画面の構成が変わって見えない場所になっていたら、既定の位置・サイズのままにする
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                              SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var titleBar = new Rect(l, t, w, 40);
        if (!screen.IntersectsWith(titleBar)) return;

        SizeToContent = SizeToContent.Manual;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = l;
        Top = t;
        Width = w;
        Height = h;
    }

    private void SaveBounds()
    {
        var b = RestoreBounds; // 最大化・最小化中は元のサイズと位置
        if (b.IsEmpty || b.Width <= 0 || b.Height <= 0) return;
        S.SettingsWindowLeft = b.Left;
        S.SettingsWindowTop = b.Top;
        S.SettingsWindowWidth = b.Width;
        S.SettingsWindowHeight = b.Height;
        S.Save();
    }

    // ---- OK / キャンセル / 適用 ----

    private void MarkDirty()
    {
        _dirty = true;
        ApplyButton.IsEnabled = true;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (_dirty) ApplyChanges();
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Apply_Click(object sender, RoutedEventArgs e) => ApplyChanges();

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        if (Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true }) return; // ドロップダウンを閉じるだけ
        e.Handled = true;
        Close();
    }

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private void BrowseImage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name } || FindName(name) is not TextBox box) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "PNG 画像を選ぶ",
            Filter = "PNG 画像 (*.png)|*.png",
        };
        try
        {
            string? dir = string.IsNullOrWhiteSpace(box.Text) ? null : System.IO.Path.GetDirectoryName(box.Text);
            if (dir != null && System.IO.Directory.Exists(dir)) dlg.InitialDirectory = dir;
        }
        catch { }
        if (dlg.ShowDialog(this) != true) return;
        box.Text = dlg.FileName;
        MarkDirty();
    }

    private void ClearImage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name } || FindName(name) is not TextBox box) return;
        if (box.Text.Length == 0) return;
        box.Text = "";
        MarkDirty();
    }

    private void RefreshHiddenList() => HiddenList.ItemsSource = _hidden.ToList();

    private void HiddenAdd_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Dock に表示しないアプリを選ぶ",
            Filter = "アプリ (*.exe;*.lnk)|*.exe;*.lnk|すべてのファイル (*.*)|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog(this) != true) return;

        bool changed = false;
        foreach (var f in dlg.FileNames)
        {
            string path = f;
            if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                && ShellHelper.TryResolveShortcut(path, out var t) && !string.IsNullOrEmpty(t))
                path = t;
            if (_hidden.Any(h => string.Equals(h, path, StringComparison.OrdinalIgnoreCase))) continue;
            _hidden.Add(path);
            changed = true;
        }
        if (!changed) return;
        RefreshHiddenList();
        MarkDirty();
    }

    private void HiddenRemove_Click(object sender, RoutedEventArgs e)
    {
        var selected = HiddenList.SelectedItems.Cast<string>().ToList();
        if (selected.Count == 0) return;
        _hidden.RemoveAll(h => selected.Any(x => string.Equals(x, h, StringComparison.OrdinalIgnoreCase)));
        RefreshHiddenList();
        MarkDirty();
    }

    private void UpdateTexts()
    {
        IconSizeText.Text = $"{(int)IconSizeSlider.Value} px";
        ScaleText.Text = $"{ScaleSlider.Value:0.0} 倍";
        MarginText.Text = $"{(int)MarginSlider.Value} px";
        LabelSizeText.Text = $"{(int)LabelSizeSlider.Value} pt";
        AnimText.Text = $"{AnimSlider.Value:0.0} 倍";
        // 自動的に隠すがオンのときは、重ならない設定は使えない(グレーアウト)
        AvoidOverlapCheck.IsEnabled = AutoHideCheck.IsChecked != true;
    }

    private void Position_SelectionChanged(object sender, SelectionChangedEventArgs e) => Setting_Changed(sender, e);

    private void Font_SelectionChanged(object sender, SelectionChangedEventArgs e) => Setting_Changed(sender, e);

    private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => Setting_Changed(sender, e);

    /// <summary>「動作設定」と「Theme」の切り替えタブ(表示を切り替えるだけで、設定は変えない)</summary>
    private void Tab_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, SettingsTabs)) return;   // 中のコンボボックスなどの選択の変更は無視
        if (BehaviorPanel == null || ThemePanel == null) return;        // 画面の初期化中
        bool theme = SettingsTabs.SelectedIndex == 1;
        // 非表示にする側も場所は確保して(Hidden)、切り替えてもウィンドウの高さが変わらないようにする
        BehaviorPanel.Visibility = theme ? Visibility.Hidden : Visibility.Visible;
        ThemePanel.Visibility = theme ? Visibility.Visible : Visibility.Hidden;
    }

    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        UpdateTexts();
        MarkDirty();
    }

    /// <summary>画面の内容を設定に反映して保存し、Dock に適用する。</summary>
    private void ApplyChanges()
    {
        S.Position = (DockPosition)Math.Max(0, PositionCombo.SelectedIndex);
        S.IconSize = (int)IconSizeSlider.Value;
        S.MaxScale = Math.Round(ScaleSlider.Value, 1);
        S.BottomMargin = (int)MarginSlider.Value;
        S.LabelFontFamily = FontCombo.SelectedIndex <= 0 ? null : FontCombo.SelectedItem as string;
        S.LabelFontSize = (int)LabelSizeSlider.Value;
        S.GenieSpeed = Math.Round(AnimSlider.Value, 1);
        bool wantBin = RecycleBinCheck.IsChecked == true;
        var existingBin = S.Items.FirstOrDefault(i => RecycleBinHelper.IsRecycleBin(i.Path));
        if (wantBin && existingBin == null)
            S.Items.Add(new DockItemSetting { Path = RecycleBinHelper.ItemPath, Name = RecycleBinHelper.DisplayName });
        else if (!wantBin && existingBin != null)
            S.Items.Remove(existingBin);
        S.ShowRunningApps = RunningAppsCheck.IsChecked == true;
        S.ShowRecentApps = RecentAppsCheck.IsChecked == true;
        S.ShowMinimizedWindows = MinimizedCheck.IsChecked == true;
        S.AnimateMinimize = AnimateCheck.IsChecked == true;
        S.UseD3DGenie = D3DGenieCheck.IsChecked == true;
        S.UseHookMinimize = HookCheck.IsChecked == true;
        S.UseD3DFan = D3DFanCheck.IsChecked == true;
        S.ClickMinimize = ClickMinimizeCheck.IsChecked == true;
        S.ShowPreview = PreviewCheck.IsChecked == true;
        S.AutoHide = AutoHideCheck.IsChecked == true;
        S.AvoidWindowOverlap = AvoidOverlapCheck.IsChecked == true;
        S.ShowLabels = LabelCheck.IsChecked == true;
        S.ShowRunningIndicator = IndicatorCheck.IsChecked == true;
        S.HideInFullScreen = FullScreenCheck.IsChecked == true;
        S.HiddenApps = _hidden.ToList();
        S.BackgroundImageLight = NullIfBlank(BgLightBox.Text);
        S.BackgroundImageDark = NullIfBlank(BgDarkBox.Text);
        S.SeparatorImageLight = NullIfBlank(SepLightBox.Text);
        S.SeparatorImageDark = NullIfBlank(SepDarkBox.Text);
        S.DotImage = NullIfBlank(DotBox.Text);

        S.Save();
        App.Current.ApplyToDock();

        _dirty = false;
        ApplyButton.IsEnabled = false;
    }
}
