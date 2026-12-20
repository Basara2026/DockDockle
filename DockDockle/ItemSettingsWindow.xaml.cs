using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace DockDockle;

/// <summary>登録アイコン 1 つ分の個別設定。</summary>
public partial class ItemSettingsWindow : Window
{
    private readonly DockItemSetting _item;
    private bool _loading = true;
    // 並び順の選択肢(メニューの上から順)
    /// <summary>「フォルダーをクリックしたとき」の選択肢の並び(画面の順)</summary>
    private static readonly FolderViewMode[] FolderModes =
    {
        FolderViewMode.Auto, FolderViewMode.Fan, FolderViewMode.Grid, FolderViewMode.List, FolderViewMode.Open,
    };

    private static readonly FolderSortOrder[] SortOrders =
    {
        FolderSortOrder.Name, FolderSortOrder.Type, FolderSortOrder.Created, FolderSortOrder.Modified,
    };
    private bool _dirty;
    private readonly bool _isFolder;

    public ItemSettingsWindow(DockItemSetting item)
    {
        _item = item;
        InitializeComponent();

        PathText.Text = item.Path;
        Title = $"アイコンの設定 - {item.DisplayName}";
        NameBox.Text = item.Name ?? "";
        ArgsBox.Text = item.Arguments ?? "";
        IconBox.Text = item.CustomIconPath ?? "";

        bool isFolder = Directory.Exists(item.Path);
        if (!isFolder && item.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
            && ShellHelper.TryResolveShortcut(item.Path, out var t))
            isFolder = Directory.Exists(t);
        _isFolder = isFolder;
        FolderPanel.Visibility = isFolder ? Visibility.Visible : Visibility.Collapsed;

        FolderModeCombo.SelectedIndex = Math.Max(0, Array.IndexOf(FolderModes, item.FolderMode));
        SortCombo.SelectedIndex = Math.Max(0, Array.IndexOf(SortOrders, item.FolderSort));
        MaxSlider.Value = Math.Clamp(item.FolderMaxItems, 1, 30);
        MaxText.Text = $"{(int)MaxSlider.Value} 件";

        RestoreSavedBounds();
        Closing += (_, _) => SaveBounds();

        _loading = false;
    }

    // ---- 位置とサイズの記憶 ----

    private void RestoreSavedBounds()
    {
        var st = App.Settings;
        if (st.ItemSettingsWindowLeft is not double l || st.ItemSettingsWindowTop is not double t) return;
        double w = Math.Max(st.ItemSettingsWindowWidth ?? Width, MinWidth);
        double? h = _isFolder ? st.ItemSettingsWindowFolderHeight : st.ItemSettingsWindowHeight;

        // 画面の構成が変わって見えない場所になっていたら、既定の位置・サイズのままにする
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                              SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (!screen.IntersectsWith(new Rect(l, t, w, 40))) return;

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = l;
        Top = t;
        Width = w;
        if (h is double hh)
        {
            SizeToContent = SizeToContent.Manual;
            Height = Math.Max(hh, 200);
        }
    }

    private void SaveBounds()
    {
        var b = RestoreBounds; // 最大化・最小化中は元のサイズと位置
        if (b.IsEmpty || b.Width <= 0 || b.Height <= 0) return;
        var st = App.Settings;
        st.ItemSettingsWindowLeft = b.Left;
        st.ItemSettingsWindowTop = b.Top;
        st.ItemSettingsWindowWidth = b.Width;
        if (_isFolder) st.ItemSettingsWindowFolderHeight = b.Height;
        else st.ItemSettingsWindowHeight = b.Height;
        st.Save();
    }

    private void Commit()
    {
        App.Settings.Save();
        App.Current.ApplyToDock();
    }

    // ---- OK / キャンセル / 適用(適用するまで設定には反映しない) ----

    private void MarkDirty()
    {
        if (_loading) return;
        _dirty = true;
        ApplyButton.IsEnabled = true;
    }

    private void ApplyChanges()
    {
        _item.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? null : NameBox.Text;
        _item.Arguments = string.IsNullOrWhiteSpace(ArgsBox.Text) ? null : ArgsBox.Text;
        _item.CustomIconPath = string.IsNullOrWhiteSpace(IconBox.Text) ? null : IconBox.Text;
        _item.FolderMode = FolderModes[Math.Clamp(FolderModeCombo.SelectedIndex, 0, FolderModes.Length - 1)];
        _item.FolderSort = SortOrders[Math.Clamp(SortCombo.SelectedIndex, 0, SortOrders.Length - 1)];
        _item.FolderMaxItems = (int)MaxSlider.Value;
        Title = $"アイコンの設定 - {_item.DisplayName}";
        Commit();
        _dirty = false;
        ApplyButton.IsEnabled = false;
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
        if (System.Windows.Input.Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true }) return; // ドロップダウンを閉じるだけ
        e.Handled = true;
        Close();
    }

    private void Edit_Changed(object sender, TextChangedEventArgs e) => MarkDirty();

    private void BrowseIcon_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "PNG 画像 (*.png)|*.png" };
        if (dlg.ShowDialog(this) != true) return;
        IconBox.Text = dlg.FileName;
        MarkDirty();
    }

    private void ClearIcon_Click(object sender, RoutedEventArgs e)
    {
        IconBox.Text = "";
        MarkDirty();
    }

    private void Combo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        MarkDirty();
    }

    private void MaxSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return; // 画面の初期化中(MaxText などがまだ無い)は何もしない
        MaxText.Text = $"{(int)MaxSlider.Value} 件";
        MarkDirty();
    }
}
