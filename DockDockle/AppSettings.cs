using System.Collections.ObjectModel;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DockDockle;

public enum FolderViewMode
{
    Fan = 0,    // ファン表示
    Open = 1,   // エクスプローラーで開く
    Auto = 2,   // 自動(通常はファン表示。件数が最大件数を超えるとグリッド表示)。保存済みの値がずれないよう、末尾の番号にしている
    Grid = 3,   // グリッド表示
    List = 4,   // リスト表示
}

public enum FolderSortOrder
{
    Name = 0,
    Created = 1,
    Modified = 2,
    Type = 3,       // 種類順(フォルダー → ファイルの拡張子順)。保存済みの値がずれないよう、末尾の番号にしている
}

public enum DockPosition
{
    Bottom = 0,
    Left = 1,
    Right = 2,
    Top = 3,
}

/// <summary>Dock に登録する 1 項目。</summary>
public sealed class DockItemSetting
{
    public string Path { get; set; } = "";
    public string? Arguments { get; set; }
    public string? Name { get; set; }

    /// <summary>アイコンの代わりに表示する PNG 画像(未指定なら通常のアイコン)。</summary>
    public string? CustomIconPath { get; set; }

    // フォルダー項目の設定
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public FolderViewMode FolderMode { get; set; } = FolderViewMode.Auto;
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public FolderSortOrder FolderSort { get; set; } = FolderSortOrder.Name;
    public int FolderMaxItems { get; set; } = 10;

    [JsonIgnore]
    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Name)) return Name!;
            if (RecycleBinHelper.IsRecycleBin(Path)) return RecycleBinHelper.DisplayName;
            var trimmed = Path.TrimEnd('\\', '/');
            string n = Directory.Exists(Path)
                ? System.IO.Path.GetFileName(trimmed)
                : System.IO.Path.GetFileNameWithoutExtension(trimmed);
            return string.IsNullOrEmpty(n) ? Path : n;
        }
    }
}

/// <summary>最近使った(登録していない)アプリ 1 件。</summary>
public sealed class RecentAppEntry
{
    /// <summary>実行ファイルのパス、またはストアアプリの shell:AppsFolder\AUMID</summary>
    public string Path { get; set; } = "";
    public string? Name { get; set; }
}

/// <summary>設定。実行ファイルと同じフォルダの settings.json に保存する。</summary>
public sealed class AppSettings
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public DockPosition Position { get; set; } = DockPosition.Bottom;
    public int IconSize { get; set; } = 48;
    public double MaxScale { get; set; } = 1.8;
    public int BottomMargin { get; set; } = 6;
    /// <summary>描画に Direct3D 11 + DirectComposition を使う(オフ、または使えない場合は WPF の描画)。</summary>
    public bool UseD3D { get; set; } = true;
    public bool AutoHide { get; set; } = false;
    /// <summary>「自動的に隠す」がオフのとき、他のウィンドウが Dock に重ならないよう作業領域を確保する。</summary>
    public bool AvoidWindowOverlap { get; set; } = true;
    public bool ShowLabels { get; set; } = true;
    /// <summary>アイコン名のフォント(未指定ならシステムの既定)。</summary>
    public string? LabelFontFamily { get; set; }
    public double LabelFontSize { get; set; } = 13;
    /// <summary>トレイアイコンのツールチップのフォント(未指定ならシステムの既定)。</summary>
    public string? TrayTipFontFamily { get; set; }
    public double TrayTipFontSize { get; set; } = 13;
    /// <summary>トレイアイコンの画像の置き換え(キーは実行ファイルのパスの小文字)。</summary>
    public Dictionary<string, TrayAppRule> TrayIconRules { get; set; } = new();
    public bool ShowRunningIndicator { get; set; } = true;
    public bool HideInFullScreen { get; set; } = true;
    public bool ShowRunningApps { get; set; } = true;
    /// <summary>タスクバーに表示されているシステムトレイアイコンを Dock に表示する。</summary>
    public bool ShowTrayIcons { get; set; } = true;
    /// <summary>タスクバーを非表示にする。</summary>
    public bool HideTaskbar { get; set; }
    /// <summary>非表示にする前のタスクバーの状態(戻すために保存する)。</summary>
    public int? TaskbarStateBeforeHide { get; set; }
    /// <summary>非表示のトレイアイコンの表示方法(Auto = 10 個まではファン、超えるときはグリッド)。</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public FolderViewMode TrayOverflowMode { get; set; } = FolderViewMode.Auto;
    /// <summary>最近使った登録外のアプリ(最大 3 つ)を、起動中のアプリの隣に表示する。</summary>
    public bool ShowRecentApps { get; set; } = true;
    /// <summary>最近使った登録外のアプリ(新しい順)。アクティブになったことのあるアプリだけを記録する。</summary>
    public List<RecentAppEntry> RecentApps { get; set; } = new();
    /// <summary>Dock に表示しないアプリ(実行ファイルのパス、またはストアアプリの shell:AppsFolder\AUMID)。登録アプリは対象外。</summary>
    public List<string> HiddenApps { get; set; } = new();
    /// <summary>Dock の見た目を変える PNG 画像のパス(未設定なら標準の見た目)。背景は 3 分割して使う。</summary>
    public string? BackgroundImageLight { get; set; }
    public string? BackgroundImageDark { get; set; }
    public string? SeparatorImageLight { get; set; }
    public string? SeparatorImageDark { get; set; }
    /// <summary>起動中のアプリに表示する点の PNG 画像のパス</summary>
    public string? DotImage { get; set; }
    /// <summary>設定画面の位置とサイズ(閉じるときに記憶する)。</summary>
    public double? SettingsWindowLeft { get; set; }
    public double? SettingsWindowTop { get; set; }
    public double? SettingsWindowWidth { get; set; }
    public double? SettingsWindowHeight { get; set; }
    /// <summary>個別設定画面(アイコンごとの設定)の位置とサイズ。位置と幅は共通、高さはフォルダーかどうかで別に覚える(項目の数が違うため)。</summary>
    public double? ItemSettingsWindowLeft { get; set; }
    public double? ItemSettingsWindowTop { get; set; }
    public double? ItemSettingsWindowWidth { get; set; }
    public double? ItemSettingsWindowHeight { get; set; }
    public double? ItemSettingsWindowFolderHeight { get; set; }
    public bool ShowMinimizedWindows { get; set; } = true;
    public bool AnimateMinimize { get; set; } = true;
    /// <summary>起動中のアプリがアクティブなときにアイコンをクリックすると最小化する。</summary>
    public bool ClickMinimize { get; set; } = true;
    /// <summary>起動中のアプリのアイコンにマウスを重ねたときにウィンドウのサムネイルを表示する。</summary>
    public bool ShowPreview { get; set; } = true;
    /// <summary>全プロセスにフック(DLL を注入)して、最小化の直前にアニメーションを始める。ウィンドウが一瞬消えるのを防ぐ。</summary>
    public bool UseHookMinimize { get; set; } = false;
    /// <summary>最小化・復元アニメーションの速さ(標準 = 1.0 倍。大きいほど速い)。</summary>
    public double GenieSpeed { get; set; } = 1.0;
    /// <summary>true にすると、最小化まわりの動作を DockDockle.log に記録する(不具合の調査用)。</summary>
    public bool DebugLog { get; set; } = false;
    /// <summary>【測定用】ファン表示のアイコンに影(DropShadowEffect)を付ける。false にすると影なしで表示する(表示の時間を比べるため)。settings.json だけで変更できる。</summary>
    public bool FanShadow { get; set; } = true;
    /// <summary>ファン表示のウィンドウを作り置きして使い回す(毎回作るのに約 45ms かかるため)。false にすると、毎回作り直す従来の動き。settings.json だけで変更できる。</summary>
    public bool FanReuseWindow { get; set; } = true;
    public ObservableCollection<DockItemSetting> Items { get; set; } = new();

    private static string FilePath => System.IO.Path.Combine(AppContext.BaseDirectory, "settings.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static AppSettings Load()
    {
        AppSettings? s = null;
        try
        {
            if (File.Exists(FilePath))
                s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options);
        }
        catch
        {
            // 壊れた設定ファイルは無視して初期値で起動
        }

        if (s == null)
        {
            s = new AppSettings();
            s.AddDefaultItems();
            s.Save();
        }
        s.Normalize();
        return s;
    }

    /// <summary>ごみ箱は常にいちばん端に置く(登録アプリの並べ替えの対象外)。</summary>
    public void EnsureBinLast()
    {
        int i = -1;
        for (int k = 0; k < Items.Count; k++)
        {
            if (RecycleBinHelper.IsRecycleBin(Items[k].Path)) { i = k; break; }
        }
        if (i >= 0 && i != Items.Count - 1) Items.Move(i, Items.Count - 1);
    }

    public void Save()
    {
        EnsureBinLast();
        try
        {
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Options));
        }
        catch
        {
            // 書き込み不可の場所に置かれている場合などは黙って無視
        }
    }

    private void AddDefaultItems()
    {
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Items.Add(new DockItemSetting { Path = System.IO.Path.Combine(win, "explorer.exe") });
        Items.Add(new DockItemSetting { Path = System.IO.Path.Combine(sys, "notepad.exe") });
        Items.Add(new DockItemSetting { Path = System.IO.Path.Combine(user, "Downloads"), Name = "ダウンロード" });
    }

    private void Normalize()
    {
        if (!Enum.IsDefined(Position)) Position = DockPosition.Bottom;
        IconSize = Math.Clamp(IconSize, 24, 128);
        MaxScale = Math.Clamp(MaxScale, 1.0, 3.0);
        BottomMargin = Math.Clamp(BottomMargin, 0, 64);
        LabelFontSize = Math.Clamp(LabelFontSize, 8, 40);
        TrayTipFontSize = Math.Clamp(TrayTipFontSize, 8, 40);
        GenieSpeed = Math.Clamp(GenieSpeed, 0.1, 5.0);
        foreach (var it in Items)
            if (it != null) it.FolderMaxItems = Math.Clamp(it.FolderMaxItems, 1, 30);
        for (int i = Items.Count - 1; i >= 0; i--)
        {
            if (Items[i] == null || string.IsNullOrWhiteSpace(Items[i].Path)) Items.RemoveAt(i);
        }
        HiddenApps ??= new List<string>();
        var hiddenSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HiddenApps.RemoveAll(h => string.IsNullOrWhiteSpace(h) || !hiddenSeen.Add(h));
        RecentApps ??= new List<RecentAppEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < RecentApps.Count; i++)
        {
            var r = RecentApps[i];
            if (r == null || string.IsNullOrWhiteSpace(r.Path) || !seen.Add(r.Path))
            {
                RecentApps.RemoveAt(i);
                i--;
            }
        }
        if (RecentApps.Count > MaxStoredRecentApps) RecentApps.RemoveRange(MaxStoredRecentApps, RecentApps.Count - MaxStoredRecentApps);
        EnsureBinLast();
    }

    /// <summary>履歴として覚えておく最大数(Dock に出すのは、そのうち起動していない最大 3 つ)。</summary>
    public const int MaxStoredRecentApps = 10;
}
