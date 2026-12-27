using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DockDockle;

// 「システムトレイ」タブ: アプリごと・状態ごとのアイコンの指定
public partial class SettingsWindow
{
    /// <summary>編集中の指定(適用するまで設定には反映しない)</summary>
    private readonly Dictionary<string, TrayAppRule> _trayRules =
        App.Settings.TrayIconRules.ToDictionary(p => p.Key, p => p.Value.Clone());
    private readonly HashSet<string> _openApps = new();

    private void BuildTrayList()
    {
        TrayPanel.Children.Clear();
        TrayPanel.Children.Add(new TextBlock
        {
            Text = "これまでに取得したトレイアイコンのアプリです。状態で見た目が変わるアプリは、一度現れた状態が一覧に加わります。",
            TextWrapping = TextWrapping.Wrap,
        });
        var refresh = new Button { Content = "一覧を更新", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 8) };
        refresh.Click += (_, _) => BuildTrayList();
        TrayPanel.Children.Add(refresh);

        foreach (var (key, app) in TrayStore.Data.Apps.OrderBy(p => Path.GetFileName(p.Value.Path), StringComparer.CurrentCultureIgnoreCase).ToList())
        {
            var box = new StackPanel();
            box.Children.Add(new TextBlock { Text = AppName(app.Path), FontWeight = FontWeights.SemiBold, ToolTip = app.Path, TextWrapping = TextWrapping.Wrap });
            var last = app.States.LastOrDefault();
            if (last != null) box.Children.Add(RuleRow(key, null, last));

            if (app.States.Count > 1)
            {
                var states = new StackPanel();
                foreach (var state in app.States) states.Children.Add(RuleRow(key, state.Hash, state));
                var expander = new Expander
                {
                    Header = $"状態ごとの指定({app.States.Count} 個)",
                    Content = states,
                    IsExpanded = _openApps.Contains(key),
                };
                expander.Expanded += (_, _) => _openApps.Add(key);
                expander.Collapsed += (_, _) => _openApps.Remove(key);
                box.Children.Add(expander);
            }
            TrayPanel.Children.Add(new Border
            {
                Child = box,
                Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 8),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0x80, 0x80, 0x80)),
            });
        }
    }

    private static string AppName(string path)
    {
        try
        {
            var description = FileVersionInfo.GetVersionInfo(path).FileDescription;
            if (!string.IsNullOrWhiteSpace(description)) return $"{description}({Path.GetFileName(path)})";
        }
        catch
        {
        }
        return Path.GetFileName(path);
    }

    /// <summary>元の画像 → 表示する画像、指定方法、参照ボタンの 1 行。hash が null ならアプリ全体の指定。</summary>
    private FrameworkElement RuleRow(string key, string? hash, TrayState state)
    {
        _trayRules.TryGetValue(key, out var app);
        var rule = hash == null ? app?.All : app?.States.GetValueOrDefault(hash);
        rule ??= new TrayIconRule();

        var original = TrayStore.Decode(state.Png);
        var shown = TrayIconImages.Load(rule)
                    ?? (hash != null && rule.Source == TrayIconSource.Default && app != null ? TrayIconImages.Load(app.All) : null)
                    ?? original;

        var row = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        Image Thumb(ImageSource? source, double size) => new()
        {
            Source = source, Width = size, Height = size, Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(Thumb(original, 24));
        row.Children.Add(new TextBlock { Text = "→", Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(Thumb(shown, 32));

        var choices = hash == null
            ? new[] { (TrayIconSource.Default, "変更なし"), (TrayIconSource.Exe, "exe のアイコン"), (TrayIconSource.Image, "PNG / ICO 画像") }
            : new[] { (TrayIconSource.Default, "全体の指定と同じ"), (TrayIconSource.Original, "変更なし"), (TrayIconSource.Exe, "exe のアイコン"), (TrayIconSource.Image, "PNG / ICO 画像") };
        var combo = new ComboBox { MinWidth = 160, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (_, text) in choices) combo.Items.Add(text);
        combo.SelectedIndex = Math.Max(0, Array.FindIndex(choices, c => c.Item1 == rule.Source));
        combo.SelectionChanged += (_, e) =>
        {
            e.Handled = true;
            var source = choices[combo.SelectedIndex].Item1;
            if (source is TrayIconSource.Exe or TrayIconSource.Image) Browse(key, hash, source, rule);
            else SetRule(key, hash, new TrayIconRule { Source = source });
            Dispatcher.BeginInvoke(BuildTrayList);   // キャンセルしたときの表示も元に戻る
        };
        row.Children.Add(combo);

        if (rule.Source is TrayIconSource.Exe or TrayIconSource.Image)
        {
            var browse = new Button { Content = "参照...", Margin = new Thickness(6, 0, 0, 0), ToolTip = rule.Path };
            browse.Click += (_, _) =>
            {
                Browse(key, hash, rule.Source, rule);
                BuildTrayList();
            };
            row.Children.Add(browse);
        }

        if (hash != null)
        {
            row.Children.Add(new TextBlock
            {
                Text = state.Tip, Margin = new Thickness(8, 0, 0, 0), MaxWidth = 420, Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
            });
        }
        return row;
    }

    private void Browse(string key, string? hash, TrayIconSource source, TrayIconRule current)
    {
        bool exe = source == TrayIconSource.Exe;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = exe ? "アイコンを使う実行ファイルを選ぶ" : "画像ファイルを選ぶ",
            Filter = exe ? "実行ファイル (*.exe)|*.exe" : "画像 (*.png;*.ico)|*.png;*.ico",
        };
        if (current.Source == source && File.Exists(current.Path)) dlg.FileName = current.Path;
        else if (exe && File.Exists(key)) dlg.FileName = key;
        if (dlg.ShowDialog(this) != true) return;

        int index = 0;
        if (exe)
        {
            if (TrayIconImages.PickExeIcon(this, dlg.FileName, current.Index) is not { } picked) return;
            index = picked;
            // 「アイコンの変更」の画面で別のファイルを選ぶことは想定しない(番号だけを使う)
        }
        SetRule(key, hash, new TrayIconRule { Source = source, Path = dlg.FileName, Index = index });
    }

    private void SetRule(string key, string? hash, TrayIconRule rule)
    {
        if (!_trayRules.TryGetValue(key, out var app)) _trayRules[key] = app = new TrayAppRule();
        if (hash == null) app.All = rule;
        else if (rule.Source == TrayIconSource.Default) app.States.Remove(hash);
        else app.States[hash] = rule;
        TrayIconImages.ClearCache();
        MarkDirty();
    }
}
