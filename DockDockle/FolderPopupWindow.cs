using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using Image = System.Windows.Controls.Image;

namespace DockDockle;

/// <summary>フォルダーの中身を、Dock のアイコンの脇にグリッド表示またはリスト表示するポップアップ。</summary>
internal sealed class FolderPopupWindow : Window
{
    /// <summary>表示する最大件数(それ以上は、並び順の先頭から)</summary>
    private const int MaxEntries = 300;
    /// <summary>影のための余白(DIP)</summary>
    private const double Shadow = 16;
    private const double Gap = 6;

    private sealed record Entry(string Name, string Path, ImageSource Icon);

    public event Action? Dismissed;
    private bool _closed;

    /// <summary>表示している間だけ true</summary>
    public bool IsOpen { get; private set; }

    public FolderPopupWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        WindowStartupLocation = WindowStartupLocation.Manual;

        SourceInitialized += (_, _) =>
        {
            IntPtr h = new WindowInteropHelper(this).Handle;
            long ex = NativeMethods.GetWindowLongPtr(h, NativeMethods.GWL_EXSTYLE).ToInt64();
            ex |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
            NativeMethods.SetWindowLongPtr(h, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));
        };
        Closed += (_, _) =>
        {
            _closed = true;
            IsOpen = false;
            FanClickCatcher.Hide(this);
        };
    }

    public void Dismiss()
    {
        if (!IsOpen) return;
        IsOpen = false;
        FanClickCatcher.Hide(this);
        if (!_closed)
        {
            try { Close(); } catch { }
        }
        Dismissed?.Invoke();
    }

    private static List<Entry> LoadEntries(FanRequest r)
    {
        var list = new List<Entry>();
        try
        {
            var all = FanWindow.ListVisible(r.FolderPath);
            IEnumerable<FileSystemInfo> ordered = r.Sort switch
            {
                FolderSortOrder.Name => all.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase),
                FolderSortOrder.Type => all
                    .OrderBy(e => e is DirectoryInfo ? 0 : 1)
                    .ThenBy(e => e is DirectoryInfo ? "" : e.Extension, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase),
                FolderSortOrder.Modified => all.OrderByDescending(e => e.LastWriteTime),
                _ => all.OrderByDescending(e => e.CreationTime),
            };
            var picked = ordered.Take(MaxEntries).ToList();
            var icons = FanWindow.LoadIcons(picked, new double[picked.Count], out _, out _);
            for (int i = 0; i < picked.Count; i++)
            {
                var e = picked[i];
                // .lnk に限り拡張子を表示しない
                string name = e is FileInfo && string.Equals(e.Extension, ".lnk", StringComparison.OrdinalIgnoreCase)
                    ? System.IO.Path.GetFileNameWithoutExtension(e.Name)
                    : e.Name;
                list.Add(new Entry(name, e.FullName, icons[i]));
            }
        }
        catch
        {
            // 読み取れない場合は「エクスプローラーで開く」だけ表示
        }
        list.Add(new Entry("エクスプローラーで開く", r.FolderPath, r.FolderIcon));
        return list;
    }

    private void OpenEntry(string path)
    {
        Dismiss();
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); } catch { }
    }

    public void Open(FanRequest r, bool grid)
    {
        var entries = r.Tray != null
            ? r.Tray.Select(t => new Entry(t.Name, t.Key, t.Icon)).ToList()
            : LoadEntries(r);
        bool light = r.Light;
        Brush fg = light ? Brushes.Black : Brushes.White;
        var hoverBrush = new SolidColorBrush(light ? Color.FromArgb(0x24, 0, 0, 0) : Color.FromArgb(0x38, 255, 255, 255));
        hoverBrush.Freeze();
        var panelBg = new SolidColorBrush(light ? Color.FromArgb(0xEE, 0xF3, 0xF3, 0xF3) : Color.FromArgb(0xEE, 0x2B, 0x2B, 0x2B));
        var panelBorder = new SolidColorBrush(light ? Color.FromArgb(0x30, 0, 0, 0) : Color.FromArgb(0x30, 255, 255, 255));

        // ---- 表示できる大きさ(ウィンドウ全体。影の余白を含む)
        var a = r.Area;
        double extent = r.IconExtent;
        double maxW, maxH;
        switch (r.Pos)
        {
            case DockPosition.Left:
                maxW = a.Right - (r.Origin.X + extent + Gap) + Shadow; maxH = a.Height; break;
            case DockPosition.Right:
                maxW = (r.Origin.X - extent - Gap) - a.Left + Shadow; maxH = a.Height; break;
            case DockPosition.Top:
                maxW = a.Width; maxH = a.Bottom - (r.Origin.Y + extent + Gap) + Shadow; break;
            default:
                maxW = a.Width; maxH = (r.Origin.Y - extent - Gap) - a.Top + Shadow; break;
        }
        maxW = Math.Max(200, maxW);
        maxH = Math.Max(160, maxH);
        double innerMaxW = maxW - Shadow * 2 - 2;
        double innerMaxH = maxH - Shadow * 2 - 2;

        // ---- 中身
        Panel content;
        const double pad = 8;
        double fontSize = Math.Max(9, r.FontSize);
        var typeface = r.Font;

        TextBlock MakeText(string text) => new()
        {
            Text = text,
            Foreground = fg,
            FontSize = fontSize,
            FontFamily = typeface ?? SystemFonts.MessageFontFamily,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        Border MakeCell(Entry en, UIElement inner, double w, double h)
        {
            var cell = new Border
            {
                Width = double.IsNaN(w) ? double.NaN : w,
                Height = double.IsNaN(h) ? double.NaN : h,
                CornerRadius = new CornerRadius(8),
                Background = Brushes.Transparent,
                Child = inner,
                ToolTip = r.Tray == null ? en.Name : new ToolTip
                {
                    Content = new TextBlock { Text = en.Name, TextWrapping = TextWrapping.Wrap, MaxWidth = 600 },
                    FontSize = fontSize,
                    FontFamily = typeface ?? SystemFonts.MessageFontFamily,
                },
                Cursor = Cursors.Hand,
            };
            cell.MouseEnter += (_, _) => cell.Background = hoverBrush;
            cell.MouseLeave += (_, _) => cell.Background = Brushes.Transparent;
            if (r.OnTray is { } onTray)
            {
                cell.MouseLeftButtonDown += (_, e) => { e.Handled = true; onTray(en.Path, TrayButton.Down); };
                cell.MouseLeftButtonUp += (_, e) => { e.Handled = true; onTray(en.Path, TrayButton.Up); };
                cell.MouseRightButtonUp += (_, e) => { e.Handled = true; onTray(en.Path, TrayButton.Right); };
            }
            else
            {
                cell.MouseLeftButtonUp += (_, e) => { e.Handled = true; OpenEntry(en.Path); };
            }
            return cell;
        }

        if (grid)
        {
            const double iconSize = 48;
            double cellW = Math.Max(92, fontSize * 7.5);
            double cellH = iconSize + 6 + fontSize * 2.7 + 14;
            int cols = (int)Math.Clamp(Math.Ceiling(Math.Sqrt(entries.Count)), 3, 8);
            cols = Math.Max(1, Math.Min(cols, (int)Math.Floor((innerMaxW - pad * 2 - 20) / cellW)));
            var wrap = new WrapPanel { Width = cols * cellW, Margin = new Thickness(pad) };
            foreach (var en in entries)
            {
                var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(4, 6, 4, 4) };
                var img = new Image { Source = en.Icon, Width = iconSize, Height = iconSize, Stretch = Stretch.Uniform };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                sp.Children.Add(img);
                var tb = MakeText(en.Name);
                tb.TextWrapping = TextWrapping.Wrap;
                tb.TextAlignment = TextAlignment.Center;
                tb.MaxHeight = fontSize * 2.7;
                tb.Margin = new Thickness(0, 6, 0, 0);
                tb.Width = cellW - 16;
                sp.Children.Add(tb);
                wrap.Children.Add(MakeCell(en, sp, cellW, cellH));
            }
            content = wrap;
        }
        else
        {
            const double iconSize = 24;
            var stack = new StackPanel { Margin = new Thickness(pad), MinWidth = 220, MaxWidth = Math.Min(420, Math.Max(220, innerMaxW - pad * 2 - 20)) };
            foreach (var en in entries)
            {
                var row = new DockPanel { Margin = new Thickness(8, 4, 12, 4), LastChildFill = true };
                var img = new Image { Source = en.Icon, Width = iconSize, Height = iconSize, Stretch = Stretch.Uniform };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                DockPanel.SetDock(img, Dock.Left);
                row.Children.Add(img);
                var tb = MakeText(en.Name);
                if (r.Tray != null)   // ツールチップの全文を折り返して表示する
                {
                    tb.TextWrapping = TextWrapping.Wrap;
                    tb.TextTrimming = TextTrimming.None;
                }
                tb.Margin = new Thickness(10, 0, 0, 0);
                tb.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(tb);
                var cell = MakeCell(en, row, double.NaN, double.NaN);
                cell.Margin = new Thickness(0, 1, 0, 1);
                stack.Children.Add(cell);
            }
            content = stack;
        }

        // ---- 大きさを決める(はみ出すときは縦スクロール)
        content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double cw = content.DesiredSize.Width, ch = content.DesiredSize.Height;
        bool scroll = ch > innerMaxH;
        double innerW = Math.Min(innerMaxW, cw + (scroll ? 18 : 0));
        double innerH = Math.Min(innerMaxH, ch);
        double wW = innerW + 2 + Shadow * 2, wH = innerH + 2 + Shadow * 2;

        var sv = new ScrollViewer
        {
            VerticalScrollBarVisibility = scroll ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = content,
            Focusable = false,
        };
        var root = new Border
        {
            Margin = new Thickness(Shadow),
            CornerRadius = new CornerRadius(12),
            Background = panelBg,
            BorderBrush = panelBorder,
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = sv,
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.35, Color = Colors.Black },
        };
        Content = root;
        D3DMirror.Attach(this);
        Width = wW;
        Height = wH;

        // ---- 位置: Dock のアイコンの先端のすぐ脇に、画面の作業領域に収まるように置く
        double L, T;
        switch (r.Pos)
        {
            case DockPosition.Left:
                L = r.Origin.X + extent + Gap - Shadow; T = r.Origin.Y - wH / 2; break;
            case DockPosition.Right:
                L = r.Origin.X - extent - Gap - wW + Shadow; T = r.Origin.Y - wH / 2; break;
            case DockPosition.Top:
                L = r.Origin.X - wW / 2; T = r.Origin.Y + extent + Gap - Shadow; break;
            default:
                L = r.Origin.X - wW / 2; T = r.Origin.Y - extent - Gap - wH + Shadow; break;
        }
        L = Math.Clamp(L, a.Left - Shadow, Math.Max(a.Left - Shadow, a.Right - wW + Shadow));
        T = Math.Clamp(T, a.Top - Shadow, Math.Max(a.Top - Shadow, a.Bottom - wH + Shadow));
        Left = L;
        Top = T;

        IsOpen = true;
        // 外側のクリックを受けるウィンドウを先に出す(あとから出す、このウィンドウが手前になる)
        if (r.AreaPx.Right > r.AreaPx.Left && r.AreaPx.Bottom > r.AreaPx.Top)
            FanClickCatcher.Show(this, r.AreaPx, Dismiss);
        Opacity = 0;
        Show();
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(110)));
    }
}
