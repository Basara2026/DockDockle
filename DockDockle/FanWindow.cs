using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Image = System.Windows.Controls.Image;

namespace DockDockle;

internal sealed class FanRequest
{
    public string FolderPath { get; init; } = "";
    public ImageSource FolderIcon { get; init; } = null!;
    public FolderSortOrder Sort { get; init; }
    public int Max { get; init; } = 10;
    /// <summary>Dock 上のフォルダーアイコンの中心(画面上の DIP 座標)</summary>
    public Point Origin { get; init; }
    /// <summary>アイコンの中心から先端までの距離</summary>
    public double IconExtent { get; init; }
    public DockPosition Pos { get; init; }
    public double IconSize { get; init; }
    public Rect Area { get; init; }
    /// <summary>Area と同じ範囲(画面のピクセル座標)。外側のクリックを受けるウィンドウに使う</summary>
    public NativeMethods.RECT AreaPx { get; init; }
    public FontFamily? Font { get; init; }
    public double FontSize { get; init; } = 13;
    public bool Light { get; init; }
    /// <summary>指定したときは、フォルダーの中身ではなく、非表示のトレイアイコンを並べる</summary>
    public IReadOnlyList<TrayEntry>? Tray { get; init; }
    public Action<string, TrayButton>? OnTray { get; init; }
}

/// <summary>フォルダーの中身を Dock のアイコンから扇状に広げて表示するオーバーレイ。</summary>
internal sealed class FanWindow : Window
{
    private enum LabelSide { Left, Right, Above, Below }

    private sealed record Entry(string Name, string Path, ImageSource Icon);

    private sealed class Placed
    {
        public StackPanel Panel = null!;   // WPF 描画のときだけ
        public double W, H, IconCx, IconCy, Cx, Cy, Angle;
        public double LabelW, LabelH;       // Direct3D 描画のときのラベルの大きさ(DIP)
        public BitmapSource? LabelBitmap;
        public string LabelKey = "";
    }

    private readonly Canvas _canvas = new();
    private readonly Stopwatch _life = Stopwatch.StartNew();   // ウィンドウを作ってからの経過(ログ用)

    public event Action? Dismissed;
    private bool _closed;

    /// <summary>ファンを表示している間だけ true(作り置きして待機しているだけのときは false)</summary>
    public bool IsOpen { get; private set; }

    /// <summary>true のとき、閉じても破棄せず、画面の外で待機させて次回に使い回す</summary>
    public bool Reusable { get; set; }

    /// <summary>破棄されていなくて、使えるか</summary>
    public bool IsUsable => !_closed;

    private const double ParkPos = -20000;
    private bool _usingD3D;   // 今のファン表示を Direct3D で描いているか

    // 使い回すウィンドウの大きさ。ウィンドウの大きさを変えると(透過ウィンドウでは)面積に比例して 30ms 以上かかるため、
    // 大きさは変えずに、位置だけ動かす。中身が収まらないときだけ大きくする(小さくはしない)
    private double _fw = 2100, _fh = 1000;

    public FanWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        // ほぼ透明だが、外側のクリックを受け取れるようにアルファ 1 にする
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        Content = _canvas;

        SourceInitialized += (_, _) =>
        {
            IntPtr h = new WindowInteropHelper(this).Handle;
            long ex = NativeMethods.GetWindowLongPtr(h, NativeMethods.GWL_EXSTYLE).ToInt64();
            ex |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
            NativeMethods.SetWindowLongPtr(h, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));
        };
        MouseDown += (_, e) => { e.Handled = true; Dismiss(); };
        Closed += (_, _) =>
        {
            _closed = true;
            IsOpen = false;
            FanClickCatcher.Hide(this);
        };
    }

    /// <summary>
    /// ファン表示を閉じる。Reusable のときは、ウィンドウを破棄せず、中身を空にして画面の外に小さく置いておく
    /// (ウィンドウを作るのに約 45ms かかるため、次回に使い回す)。そうでなければ破棄する。
    /// </summary>
    public void Dismiss()
    {
        if (!IsOpen) return;
        IsOpen = false;
        FanClickCatcher.Hide(this);
        if (_usingD3D)
        {
            _usingD3D = false;
            HideD3D();
            Dismissed?.Invoke();
            return;
        }
        if (Reusable && !_closed)
        {
            Park();
        }
        else
        {
            try { Close(); } catch { }
        }
        Dismissed?.Invoke();
    }

    /// <summary>中身を空にして、画面の外へ移しておく(大きさはそのまま。表示したままなので、次に開くときに作り直し・大きさ変更をせずに済む)。</summary>
    private void Park()
    {
        _canvas.Children.Clear();
        Left = ParkPos;
        Top = ParkPos;
    }

    /// <summary>
    /// あらかじめウィンドウを作って、画面の外で待機させておく。最初のファン表示が遅くならないように、起動後の空き時間に呼ぶ。
    /// areaW / areaH は作業領域の大きさ(DIP)。
    /// </summary>
    public void Prepare(double areaW, double areaH, NativeMethods.RECT areaPx)
    {
        if (_closed || IsVisible) return;
        if (App.Settings.UseD3D && PrepareD3D(areaPx)) return;   // Direct3D で描くなら、WPF のウィンドウは作らない
        Reusable = true;
        Width = Math.Min(_fw, areaW);
        Height = Math.Min(_fh, areaH);
        Park();
        Show();
    }

    private const int IconPx = 128;

    /// <summary>表示する max 件を、遠い順(奥 → 手前)に選ぶ。</summary>
    private static List<FileSystemInfo> PickEntries(List<FileSystemInfo> all, FolderSortOrder sort, int max)
    {
        IEnumerable<FileSystemInfo> src = all;
        return sort switch
        {
            // 名前順: 先頭から max 件を A→Z の順に(奥から手前へ)
            FolderSortOrder.Name => src.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).Take(max).ToList(),
            // 種類順: フォルダー → ファイル(拡張子の順、同じ拡張子は名前順)。先頭から max 件を、奥から手前へ
            FolderSortOrder.Type => src
                .OrderBy(e => e is DirectoryInfo ? 0 : 1)
                .ThenBy(e => e is DirectoryInfo ? "" : e.Extension, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
                .Take(max).ToList(),
            // 日時順: 新しい max 件を、古い順に(いちばん新しいものが手前)
            FolderSortOrder.Modified => src.OrderByDescending(e => e.LastWriteTime).Take(max).Reverse().ToList(),
            _ => src.OrderByDescending(e => e.CreationTime).Take(max).Reverse().ToList(),
        };
    }

    internal static List<FileSystemInfo> ListVisible(string folder) =>
        new DirectoryInfo(folder).EnumerateFileSystemInfos()
            .Where(e => (e.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
            .ToList();

    /// <summary>フォルダー内の表示できる項目が、n 件を超えているか(読めないときは false)。</summary>
    internal static bool HasMoreThan(string folder, int n)
    {
        try
        {
            return new DirectoryInfo(folder).EnumerateFileSystemInfos()
                .Where(e => (e.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                .Skip(Math.Max(0, n)).Any();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>ファイルの「版」: 更新日時とサイズが同じなら、同じアイコンとみなす。</summary>
    private static long StampOf(FileSystemInfo e) => e.LastWriteTimeUtc.Ticks ^ (e is FileInfo f ? f.Length : 0);

    /// <summary>
    /// アイコンを取得する。キャッシュにあるものはそのまま使い、ないものは最大 4 本のスレッド(シェルの都合で STA)で並列に読む。
    /// ms には、1 つずつの取得時間(キャッシュから取ったものは 0)を入れる。
    /// </summary>
    internal static ImageSource[] LoadIcons(List<FileSystemInfo> items, double[] ms, out int cached, out int workers)
    {
        var result = new ImageSource?[items.Count];
        var misses = new List<int>();
        cached = 0;
        _ = IconLoader.PlaceholderImage;   // 別スレッドで作らないよう、先に UI スレッドで作っておく
        for (int i = 0; i < items.Count; i++)
        {
            if (IconLoader.TryGetCached(items[i].FullName, StampOf(items[i]), IconPx, out var img))
            {
                result[i] = img;
                cached++;
            }
            else
            {
                misses.Add(i);
            }
        }

        void LoadOne(int i)
        {
            long t0 = Stopwatch.GetTimestamp();
            var e = items[i];
            var img = IconLoader.Load(e.FullName, IconPx, useCache: false);
            result[i] = img;
            ms[i] = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            if (!IconLoader.IsPlaceholder(img)) IconLoader.PutCached(e.FullName, StampOf(e), IconPx, img);
        }

        workers = Math.Min(4, misses.Count);
        if (workers <= 1)
        {
            foreach (int i in misses) LoadOne(i);
        }
        else
        {
            int next = -1;
            var threads = new Thread[workers];
            for (int w = 0; w < workers; w++)
            {
                threads[w] = new Thread(() =>
                {
                    int m;
                    while ((m = Interlocked.Increment(ref next)) < misses.Count)
                    {
                        try { LoadOne(misses[m]); } catch { }
                    }
                })
                { IsBackground = true, Name = "DockDockle fan icons" };
                threads[w].SetApartmentState(ApartmentState.STA);
                threads[w].Start();
            }
            foreach (var t in threads) t.Join();
        }

        var final = new ImageSource[items.Count];
        for (int i = 0; i < items.Count; i++) final[i] = result[i] ?? IconLoader.PlaceholderImage;
        return final;
    }

    /// <summary>遠い順(奥 → 手前)に並べたエントリを返す。(DebugLog が true のとき、かかった時間を DockDockle.log に記録する)</summary>
    private static List<Entry> LoadEntries(FanRequest r)
    {
        var list = new List<Entry>();
        var sw = Stopwatch.StartNew();
        double enumMs = 0, sortMs = 0, iconsMs = 0;
        int total = 0, cachedCount = 0, workerCount = 0;
        var timings = new List<(string Name, double Ms)>();
        try
        {
            var all = ListVisible(r.FolderPath);
            total = all.Count;
            enumMs = sw.Elapsed.TotalMilliseconds;
            sw.Restart();

            var picked = PickEntries(all, r.Sort, Math.Max(1, r.Max));
            sortMs = sw.Elapsed.TotalMilliseconds;
            sw.Restart();

            var ms = new double[picked.Count];
            var icons = LoadIcons(picked, ms, out cachedCount, out workerCount);
            for (int i = 0; i < picked.Count; i++)
            {
                var e = picked[i];
                // .lnk に限り拡張子を表示しない
                string name = e is FileInfo && string.Equals(e.Extension, ".lnk", StringComparison.OrdinalIgnoreCase)
                    ? System.IO.Path.GetFileNameWithoutExtension(e.Name)
                    : e.Name;
                list.Add(new Entry(name, e.FullName, icons[i]));
                timings.Add((e.Name, ms[i]));
            }
            iconsMs = sw.Elapsed.TotalMilliseconds;
        }
        catch
        {
            // 読み取れない場合は「エクスプローラーで開く」だけ表示
        }

        if (App.Settings.DebugLog)
        {
            var slowest = string.Join(", ", timings.Where(t => t.Ms > 0).OrderByDescending(t => t.Ms).Take(3).Select(t => $"{t.Name} {t.Ms:F1}ms"));
            AppLog.Write($"fan load: dir=\"{r.FolderPath}\" sort={r.Sort} files={total} shown={list.Count}/{r.Max} " +
                         $"enumerate={enumMs:F1}ms sort={sortMs:F1}ms icons={iconsMs:F1}ms (cached={cachedCount}, loaded={list.Count - cachedCount} on {workerCount} thread(s)" +
                         (slowest.Length > 0 ? $", slowest: {slowest}" : "") + ")");
        }
        return list;
    }

    /// <summary>
    /// 起動の後、手の空いたときに呼ぶ「準備運動」。初めてのファン表示でだけ遅くなる原因(並べ替えやアイコン取得のコードの初回の準備、
    /// フォントや影の効果の読み込み)を先に済ませておく。
    /// </summary>
    public static void WarmUp()
    {
        var sw = Stopwatch.StartNew();
        try
        {
            // UI 部品の初回の作成(UI スレッド)
            var req = new FanRequest { FontSize = 13, Light = ThemeHelper.IsLight() };
            var panel = MakeEntry(new Entry("Warm-up", "", IconLoader.PlaceholderImage), 64, LabelSide.Left, 0, req);
            panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }
        catch
        {
        }
        double uiMs = sw.Elapsed.TotalMilliseconds;

        // 並べ替え・アイコン取得の初回の準備(背景スレッド)
        var th = new Thread(() =>
        {
            try
            {
                var sw2 = Stopwatch.StartNew();
                string dir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                var all = ListVisible(dir);
                foreach (var order in new[] { FolderSortOrder.Name, FolderSortOrder.Type, FolderSortOrder.Created, FolderSortOrder.Modified })
                    PickEntries(all, order, 20);
                IconLoader.Load(dir, IconPx, useCache: false);
                IconLoader.Load(System.IO.Path.Combine(dir, "explorer.exe"), IconPx, useCache: false);
                AppLog.Write($"fan warm-up: ui={uiMs:F1}ms background={sw2.Elapsed.TotalMilliseconds:F1}ms");
            }
            catch
            {
            }
        })
        { IsBackground = true, Name = "DockDockle fan warm-up", Priority = ThreadPriority.BelowNormal };
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
    }

    public void Open(FanRequest r)
    {
        var swOpen = Stopwatch.StartNew();
        bool reused = IsVisible;   // 作り置きして待機していたウィンドウを使い回すか
        _canvas.Children.Clear();

        // 手前(Dock に近い方)から並べる。いちばん奥が「エクスプローラーで開く」
        var items = new List<Entry>();
        double tLoadEnd;
        if (r.Tray != null)
        {
            items.AddRange(r.Tray.Select(t => new Entry(t.Name, t.Key, t.Icon)));
            tLoadEnd = swOpen.Elapsed.TotalMilliseconds;
        }
        else
        {
            var farToNear = LoadEntries(r);
            tLoadEnd = swOpen.Elapsed.TotalMilliseconds;
            for (int j = farToNear.Count - 1; j >= 0; j--) items.Add(farToNear[j]);
            items.Add(new Entry("エクスプローラーで開く", r.FolderPath, r.FolderIcon));
        }
        int k = items.Count;
        bool d3d = TryUseD3D(r);   // Direct3D 11 で描くか(使えない・オフのときは WPF)
        double scalePx = r.Area.Width > 0 ? (r.AreaPx.Right - r.AreaPx.Left) / r.Area.Width : 1;   // DIP → px

        bool vertical = r.Pos is DockPosition.Left or DockPosition.Right;
        double s = Math.Max(44, r.IconSize);
        double W = r.Area.Width, H = r.Area.Height;
        var o = new Point(r.Origin.X - r.Area.Left, r.Origin.Y - r.Area.Top);

        // 扇の形: 奥へ行くほど横にそれ、傾きも大きくなる
        double step = s * 1.27;
        // 全文のツールチップが上下で重ならないよう、いちばん高いラベルに合わせて間隔を広げる
        if (r.Tray != null && r.Pos is DockPosition.Top or DockPosition.Bottom)
        {
            foreach (var item in items)
            {
                var probe = BuildLabelBorder(item, r, 0);
                probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                step = Math.Max(step, probe.DesiredSize.Height + 6);
            }
        }
        double b = s * 0.078, e2 = s * 0.0198;
        double first = r.IconExtent + s * 0.7;

        double avail = r.Pos switch
        {
            DockPosition.Bottom => o.Y - 8,
            DockPosition.Left => W - o.X - 8,
            DockPosition.Top => H - o.Y - 8,
            _ => o.X - 8,
        };
        if (first + (k - 1) * step + s / 2 > avail)
            step = Math.Max(s * 0.7, (avail - first - s / 2) / Math.Max(1, k - 1));

        double latMax = b * (k - 1) + e2 * (k - 1) * (k - 1);
        double bend = 1; // 下: 右へ曲がる / 左右: 下へ曲がる。余裕がなければ反対へ
        if (!vertical)
        {
            double right = W - o.X - s, left = o.X - s;
            if (right < latMax && left > right) bend = -1;
        }
        else
        {
            double down = H - o.Y - s, up = o.Y - s;
            if (down < latMax && up > down) bend = -1;
        }

        LabelSide side = !vertical ? (bend > 0 ? LabelSide.Left : LabelSide.Right)
                                   : (bend > 0 ? LabelSide.Above : LabelSide.Below);
        double labelRot = r.Pos switch
        {
            DockPosition.Left => 90,
            DockPosition.Right => 90,
            _ => 0,
        };

        var placed = new List<Placed>(k);
        for (int i = 0; i < k; i++)
        {
            double t = first + i * step;
            double lat = bend * (b * i + e2 * i * i);
            double theta = Math.Atan((b + 2 * e2 * i) / step) * 180 / Math.PI;

            double cx, cy, angle;
            switch (r.Pos)
            {
                case DockPosition.Left:
                    cx = o.X + t; cy = o.Y + lat; angle = bend * theta; break;
                case DockPosition.Right:
                    cx = o.X - t; cy = o.Y + lat; angle = -bend * theta; break;
                case DockPosition.Top:
                    cx = o.X + lat; cy = o.Y + t; angle = -bend * theta; break;
                default:
                    cx = o.X + lat; cy = o.Y - t; angle = bend * theta; break;
            }

            if (d3d)
            {
                var lab = RenderLabel(items[i], r, labelRot, scalePx);
                placed.Add(new Placed { Cx = cx, Cy = cy, Angle = angle, LabelBitmap = lab.Bmp, LabelW = lab.W, LabelH = lab.H, LabelKey = lab.Key });
            }
            else
            {
                var panel = MakeEntry(items[i], s, side, labelRot, r);
                placed.Add(new Placed { Panel = panel, Cx = cx, Cy = cy, Angle = angle });
            }
        }

        double tBuildEnd = swOpen.Elapsed.TotalMilliseconds;

        // サイズを測って、アイコン中心が (Cx, Cy) になる位置を求める
        foreach (var p in placed)
        {
            if (d3d)
            {
                // パネルを作らずに、WPF のパネルと同じ大きさを計算する(アイコンとラベルの間のすき間を含む)
                double gapSide = 14, gapVert = Math.Max(14, s * 0.5);
                if (side is LabelSide.Left or LabelSide.Right)
                {
                    p.W = p.LabelW + gapSide + s;
                    p.H = Math.Max(p.LabelH, s);
                }
                else
                {
                    p.W = Math.Max(p.LabelW, s);
                    p.H = p.LabelH + gapVert + s;
                }
            }
            else
            {
                p.Panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                p.W = p.Panel.DesiredSize.Width;
                p.H = p.Panel.DesiredSize.Height;
            }
            switch (side)
            {
                case LabelSide.Left: p.IconCx = p.W - s / 2; p.IconCy = p.H / 2; break;
                case LabelSide.Right: p.IconCx = s / 2; p.IconCy = p.H / 2; break;
                case LabelSide.Above: p.IconCx = p.W / 2; p.IconCy = p.H - s / 2; break;
                default: p.IconCx = p.W / 2; p.IconCy = s / 2; break;
            }
        }

        // 画面からはみ出さないように全体をずらす
        double minL = double.MaxValue, minT = double.MaxValue, maxR = double.MinValue, maxB = double.MinValue;
        foreach (var p in placed)
        {
            double l = p.Cx - p.IconCx, tp = p.Cy - p.IconCy;
            minL = Math.Min(minL, l); minT = Math.Min(minT, tp);
            maxR = Math.Max(maxR, l + p.W); maxB = Math.Max(maxB, tp + p.H);
        }
        double shiftX = Math.Max(0, 4 - minL) - Math.Max(0, maxR - (W - 4));
        double shiftY = Math.Max(0, 4 - minT) - Math.Max(0, maxB - (H - 4));

#if USE_D3D_GENIE
        if (d3d)
        {
            if (OpenD3D(r, items, placed, side, s, shiftX, shiftY, o, scalePx, swOpen, tLoadEnd, tBuildEnd)) return;
            Open(r);   // Direct3D で開けなかったときは、WPF の描画でやり直す
            return;
        }
#endif

        // ウィンドウは、中身(回転したあとの範囲 + 影の分 + 飛び出し始めの Dock のアイコン)を囲む大きさだけにする。
        // 画面いっぱいの透過ウィンドウは、表示に 50ms 以上かかるため
        double bl = double.MaxValue, bt = double.MaxValue, br = double.MinValue, bb = double.MinValue, startR = 0;
        foreach (var p in placed)
        {
            double cx0 = p.Cx + shiftX, cy0 = p.Cy + shiftY;
            double l0 = cx0 - p.IconCx, t0 = cy0 - p.IconCy;
            double rad = p.Angle * Math.PI / 180, cos = Math.Cos(rad), sin = Math.Sin(rad);
            foreach (var (px, py) in new[] { (l0, t0), (l0 + p.W, t0), (l0, t0 + p.H), (l0 + p.W, t0 + p.H) })
            {
                double dx = px - cx0, dy = py - cy0;
                double rx = cx0 + dx * cos - dy * sin, ry = cy0 + dx * sin + dy * cos;
                bl = Math.Min(bl, rx); br = Math.Max(br, rx);
                bt = Math.Min(bt, ry); bb = Math.Max(bb, ry);
            }
            startR = Math.Max(startR, 0.3 * Math.Max(p.W, p.H));
        }
        bl = Math.Min(bl, o.X - startR); br = Math.Max(br, o.X + startR);
        bt = Math.Min(bt, o.Y - startR); bb = Math.Max(bb, o.Y + startR);
        const double pad = 28;
        double wl = Math.Max(0, bl - pad), wt = Math.Max(0, bt - pad);
        double wr = Math.Min(W, br + pad), wb = Math.Min(H, bb + pad);
        double ox, oy, ww, wh;
        if (Reusable)
        {
            // 使い回すウィンドウは、大きさを変えない(必要なときだけ大きくする)。中身の範囲が収まる位置に置く
            _fw = Math.Max(_fw, Math.Ceiling(wr - wl));
            _fh = Math.Max(_fh, Math.Ceiling(wb - wt));
            ww = Math.Min(_fw, W);
            wh = Math.Min(_fh, H);
            ox = Math.Max(0, Math.Min(wl, W - ww));
            oy = Math.Max(0, Math.Min(wt, H - wh));
        }
        else
        {
            ox = wl;
            oy = wt;
            ww = Math.Max(1, wr - wl);
            wh = Math.Max(1, wb - wt);
        }
        Left = r.Area.Left + ox;
        Top = r.Area.Top + oy;
        Width = ww;
        Height = wh;

        for (int i = 0; i < placed.Count; i++)
        {
            var p = placed[i];
            double cx = p.Cx + shiftX, cy = p.Cy + shiftY;
            Canvas.SetLeft(p.Panel, cx - p.IconCx - ox);
            Canvas.SetTop(p.Panel, cy - p.IconCy - oy);

            var scale = new ScaleTransform(0.3, 0.3, p.IconCx, p.IconCy);
            var rotate = new RotateTransform(p.Angle, p.IconCx, p.IconCy);
            var move = new TranslateTransform(o.X - cx, o.Y - cy);
            p.Panel.RenderTransform = new TransformGroup { Children = { scale, rotate, move } };
            p.Panel.Opacity = 0;
            _canvas.Children.Add(p.Panel);

            // クリックで開く
            string path = items[i].Path;
            if (r.OnTray is { } onTray)
            {
                p.Panel.AddHandler(MouseLeftButtonDownEvent, new MouseButtonEventHandler((_, ev) => { ev.Handled = true; onTray(path, TrayButton.Down); }), true);
                p.Panel.MouseRightButtonUp += (_, ev) => { ev.Handled = true; onTray(path, TrayButton.Right); };
            }
            p.Panel.MouseLeftButtonUp += (_, ev) =>
            {
                ev.Handled = true;
                if (r.OnTray != null) { r.OnTray(path, TrayButton.Up); return; }
                Dismiss();
                try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); } catch { }
            };

            // 飛び出すアニメーション(Dock のアイコン位置から)
            var begin = TimeSpan.FromMilliseconds(i * 18);
            var dur = TimeSpan.FromMilliseconds(240);
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, dur) { BeginTime = begin, EasingFunction = ease });
            move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, dur) { BeginTime = begin, EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, dur) { BeginTime = begin, EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, dur) { BeginTime = begin, EasingFunction = ease });
            p.Panel.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(160)) { BeginTime = begin });
        }

        double tLayoutEnd = swOpen.Elapsed.TotalMilliseconds;
        if (App.Settings.DebugLog)
        {
            // 最初の画面が出る(次の描画が始まる)までの時間も記録する
            EventHandler? onRender = null;
            onRender = (_, _) =>
            {
                CompositionTarget.Rendering -= onRender;
                AppLog.Write($"fan first render: {swOpen.Elapsed.TotalMilliseconds:F1}ms after Open() started ({swOpen.Elapsed.TotalMilliseconds - tLayoutEnd:F1}ms after Show())");
            };
            CompositionTarget.Rendering += onRender;
        }

        IsOpen = true;
        // 外側のクリックを受けるウィンドウを先に出す(あとから出す、このファンのウィンドウが手前になる)
        if (r.AreaPx.Right > r.AreaPx.Left && r.AreaPx.Bottom > r.AreaPx.Top)
            FanClickCatcher.Show(this, r.AreaPx, Dismiss);
        Show();
        if (reused)
        {
            // 待機していたウィンドウを、Dock などよりも手前へ出す
            NativeMethods.SetWindowPos(new WindowInteropHelper(this).Handle, new IntPtr(-1), 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
        double tShowEnd = swOpen.Elapsed.TotalMilliseconds;
        AppLog.Write($"fan open: window={(reused ? "reused" : "new")} shadow={(App.Settings.FanShadow ? "on" : "off")} items={k} size={Width:F0}x{Height:F0}dip (area {W:F0}x{H:F0}) | " +
                     $"load={tLoadEnd:F1}ms build(MakeEntry)={tBuildEnd - tLoadEnd:F1}ms layout={tLayoutEnd - tBuildEnd:F1}ms Show()={tShowEnd - tLayoutEnd:F1}ms total={tShowEnd:F1}ms");
    }

#if USE_D3D_GENIE
    private static FanD3D? _d3dShared;
    private static bool _d3dFailed;

    /// <summary>Direct3D の描画の準備(デバイス・ウィンドウ・シェーダーの作成)。失敗したら以後は WPF の描画にする。</summary>
    private static bool EnsureD3D(NativeMethods.RECT areaPx)
    {
        int w = areaPx.Right - areaPx.Left, h = areaPx.Bottom - areaPx.Top;
        if (w <= 0 || h <= 0 || _d3dFailed) return false;
        try
        {
            _d3dShared ??= new FanD3D(w, h);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write("fan d3d unavailable: " + ex.Message);
            _d3dFailed = true;
            _d3dShared = null;
            return false;
        }
    }

    private bool TryUseD3D(FanRequest r) => App.Settings.UseD3D && EnsureD3D(r.AreaPx);
    private bool PrepareD3D(NativeMethods.RECT areaPx) => EnsureD3D(areaPx);
    private void HideD3D() => _d3dShared?.Hide();

    /// <summary>アプリの終了時に、Direct3D の描画を後始末する。</summary>
    public static void ShutdownRenderer()
    {
        try { _d3dShared?.Dispose(); } catch { }
        _d3dShared = null;
    }

    private bool OpenD3D(FanRequest r, List<Entry> items, List<Placed> placed, LabelSide side, double s,
        double shiftX, double shiftY, Point o, double scalePx, Stopwatch swOpen, double tLoadEnd, double tBuildEnd)
    {
        try
        {
            double gapSide = 14, gapVert = Math.Max(14, s * 0.5);
            var list = new List<FanItem>(placed.Count);
            for (int i = 0; i < placed.Count; i++)
            {
                var p = placed[i];
                double ll, lt;
                switch (side)
                {
                    case LabelSide.Left: ll = 0; lt = (p.H - p.LabelH) / 2; break;
                    case LabelSide.Right: ll = s + gapSide; lt = (p.H - p.LabelH) / 2; break;
                    case LabelSide.Above: ll = (p.W - p.LabelW) / 2; lt = 0; break;
                    default: ll = (p.W - p.LabelW) / 2; lt = s + gapVert; break;
                }
                double cx = p.Cx + shiftX, cy = p.Cy + shiftY;
                list.Add(new FanItem
                {
                    Path = items[i].Path,
                    Icon = items[i].Icon,
                    LabelBitmap = p.LabelBitmap!,
                    LabelKey = p.LabelKey,
                    LabelLeft = ll, LabelTop = lt, LabelW = p.LabelW, LabelH = p.LabelH,
                    PanelW = p.W, PanelH = p.H, IconCx = p.IconCx, IconCy = p.IconCy,
                    Cx = cx, Cy = cy, Angle = p.Angle,
                    StartDx = o.X - cx, StartDy = o.Y - cy,
                });
            }
            double tPrepared = swOpen.Elapsed.TotalMilliseconds;

            IsOpen = true;
            _usingD3D = true;
            _d3dShared!.Open(r.AreaPx, scalePx, s, list,
                path =>
                {
                    Dismiss();
                    try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); } catch { }
                },
                Dismiss,
                r.OnTray);
            double tEnd = swOpen.Elapsed.TotalMilliseconds;
            AppLog.Write($"fan open: renderer=d3d items={list.Count} | load={tLoadEnd:F1}ms labels+layout={tBuildEnd - tLoadEnd:F1}ms " +
                         $"prepare={tPrepared - tBuildEnd:F1}ms textures+show={tEnd - tPrepared:F1}ms total={tEnd:F1}ms");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write("fan d3d open failed: " + ex.Message);
            IsOpen = false;
            _usingD3D = false;
            _d3dFailed = true;
            try { _d3dShared?.Dispose(); } catch { }
            _d3dShared = null;
            return false;
        }
    }
#else
    private bool TryUseD3D(FanRequest r) => false;
    private bool PrepareD3D(NativeMethods.RECT areaPx) => false;
    private void HideD3D() { }
    public static void ShutdownRenderer() { }
#endif

    /// <summary>名前のラベル(角丸の枠の中に文字)。WPF 描画でも Direct3D 描画でも、同じ見た目にする。</summary>
    private static Border BuildLabelBorder(Entry entry, FanRequest r, double labelRot)
    {
        var text = new TextBlock
        {
            Text = entry.Name,
            MaxWidth = 260,
            // トレイのツールチップは、折り返して全文を表示する
            TextTrimming = r.Tray != null ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            TextWrapping = r.Tray != null ? TextWrapping.Wrap : TextWrapping.NoWrap,
            FontSize = r.FontSize,
            Foreground = r.Light ? Brushes.Black : Brushes.White,
        };
        if (r.Font != null) text.FontFamily = r.Font;

        var label = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 3, 10, 3),
            Background = new SolidColorBrush(r.Light ? Color.FromArgb(0xEE, 0xF9, 0xF9, 0xF9) : Color.FromArgb(0xEE, 0x2B, 0x2B, 0x2B)),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(r.Light ? Color.FromArgb(0x30, 0, 0, 0) : Color.FromArgb(0x30, 255, 255, 255)),
            Child = text,
        };
        if (labelRot != 0) label.LayoutTransform = new RotateTransform(labelRot);
        return label;
    }

    private static readonly Dictionary<string, (BitmapSource Bmp, double W, double H)> LabelCache = new();

    /// <summary>ラベルを画像にする(Direct3D 描画用)。同じ文字・見た目・倍率なら、前回の画像を使い回す。W、H は DIP。</summary>
    private static (BitmapSource Bmp, double W, double H, string Key) RenderLabel(Entry entry, FanRequest r, double labelRot, double scale)
    {
        string key = $"{entry.Name}|{r.Font?.Source}|{r.FontSize}|{r.Light}|{labelRot}|{scale:F3}|{r.Tray != null}";
        if (LabelCache.TryGetValue(key, out var hit)) return (hit.Bmp, hit.W, hit.H, key);

        var border = BuildLabelBorder(entry, r, labelRot);
        border.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = border.DesiredSize;
        border.Arrange(new Rect(size));
        int pw = Math.Max(1, (int)Math.Ceiling(size.Width * scale)), ph = Math.Max(1, (int)Math.Ceiling(size.Height * scale));
        var rtb = new RenderTargetBitmap(pw, ph, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        rtb.Render(border);
        rtb.Freeze();

        if (LabelCache.Count > 400) LabelCache.Clear();
        LabelCache[key] = (rtb, size.Width, size.Height);
        return (rtb, size.Width, size.Height, key);
    }

    private static StackPanel MakeEntry(Entry entry, double s, LabelSide side, double labelRot, FanRequest r)
    {
        var img = new Image
        {
            Source = entry.Icon,
            Width = s,
            Height = s,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(1, 1),
            // アイコンに影を付ける(測定用に、settings.json の FanShadow で切り替えられる)
            Effect = App.Settings.FanShadow
                ? new DropShadowEffect
                {
                    Color = Colors.Black,
                    BlurRadius = 12,
                    ShadowDepth = 3,
                    Direction = 270,
                    Opacity = 0.55,
                }
                : null,
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        var label = BuildLabelBorder(entry, r, labelRot);

        double gapSide = 14;
        double gapVert = Math.Max(14, s * 0.5);
        var panel = new StackPanel { Background = Brushes.Transparent, Cursor = Cursors.Hand };
        switch (side)
        {
            case LabelSide.Left:
                panel.Orientation = Orientation.Horizontal;
                label.VerticalAlignment = VerticalAlignment.Center;
                label.Margin = new Thickness(0, 0, gapSide, 0);
                img.VerticalAlignment = VerticalAlignment.Center;
                panel.Children.Add(label); panel.Children.Add(img);
                break;
            case LabelSide.Right:
                panel.Orientation = Orientation.Horizontal;
                label.VerticalAlignment = VerticalAlignment.Center;
                label.Margin = new Thickness(gapSide, 0, 0, 0);
                img.VerticalAlignment = VerticalAlignment.Center;
                panel.Children.Add(img); panel.Children.Add(label);
                break;
            case LabelSide.Above:
                panel.Orientation = Orientation.Vertical;
                label.HorizontalAlignment = HorizontalAlignment.Center;
                label.Margin = new Thickness(0, 0, 0, gapVert);
                img.HorizontalAlignment = HorizontalAlignment.Center;
                panel.Children.Add(label); panel.Children.Add(img);
                break;
            default:
                panel.Orientation = Orientation.Vertical;
                label.HorizontalAlignment = HorizontalAlignment.Center;
                label.Margin = new Thickness(0, gapVert, 0, 0);
                img.HorizontalAlignment = HorizontalAlignment.Center;
                panel.Children.Add(img); panel.Children.Add(label);
                break;
        }

        panel.MouseEnter += (_, _) => { if (img.RenderTransform is ScaleTransform st) { st.ScaleX = 1.15; st.ScaleY = 1.15; } };
        panel.MouseLeave += (_, _) => { if (img.RenderTransform is ScaleTransform st) { st.ScaleX = 1; st.ScaleY = 1; } };
        panel.MouseLeftButtonDown += (_, e) => e.Handled = true;
        panel.MouseRightButtonDown += (_, e) => e.Handled = true;
        return panel;
    }
}
