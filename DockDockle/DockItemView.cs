using System.Windows.Controls;
using System.Windows.Media;
using Shape = System.Windows.Shapes.Shape;

namespace DockDockle;

internal enum DockItemKind
{
    Pinned,     // Dock に登録した項目
    Running,    // 登録していないが起動中のアプリ
    Recent,     // 登録していない、最近使ったアプリ(今は起動していない)
    Minimized,  // 最小化されたウィンドウ
    RecycleBin, // ごみ箱(いちばん端に固定)
    Tray,       // システムトレイアイコン
    TrayOverflow, // 非表示のシステムトレイアイコンをまとめた項目
}

/// <summary>画面上の 1 アイコン分の実行時状態。</summary>
internal sealed class DockItemView
{
    public DockItemSetting Setting { get; init; } = null!;
    public DockItemKind Kind { get; init; } = DockItemKind.Pinned;
    public string ExePath { get; set; } = "";
    public bool IsExe { get; set; }
    public string AppKey { get; set; } = "";
    public bool IsFolder { get; set; }
    /// <summary>アプリ(.exe / ショートカット / ストアアプリ)か。フォルダーでもアプリでもなければファイル。</summary>
    public bool IsApp { get; set; }
    /// <summary>登録項目の種類(0 = アプリ、1 = フォルダー、2 = ファイル)。登録項目以外は -1。並べ替えは同じ種類の中だけ。</summary>
    public int PinGroup => Kind != DockItemKind.Pinned ? -1 : IsFolder ? 1 : IsApp ? 0 : 2;
    /// <summary>区切り線で分けるグループ: 0 = 登録アプリ、1 = 登録していないアプリ(起動中・最近使った)、2 = フォルダー・ファイル・最小化・ごみ箱</summary>
    public int DisplayGroup => Kind switch
    {
        DockItemKind.Pinned => PinGroup == 0 ? 0 : 2,
        DockItemKind.Running or DockItemKind.Recent => 1,
        DockItemKind.Tray or DockItemKind.TrayOverflow => 3,
        DockItemKind.RecycleBin when AfterTray => 3,
        _ => 2,
    };
    public bool IsRecycleBin { get; set; }
    public TrayIconInfo? Tray { get; set; }
    /// <summary>ごみ箱: 前にトレイアイコンがあるときは、区切り線を入れずに同じグループにする</summary>
    public bool AfterTray { get; set; }
    /// <summary>ごみ箱にものが入っているか(アイコンの切り替え用)</summary>
    public bool BinFull { get; set; }
    /// <summary>アイコン本体の画像(ごみ箱のアイコン差し替え用)</summary>
    public Image? MainImage { get; set; }
    /// <summary>通常時のアイコン(ファン表示中に差し替えたあと元に戻すため)</summary>
    public ImageSource? NormalIcon { get; set; }
    public string FolderPath { get; set; } = "";
    public string DisplayName => Setting.DisplayName;

    public Grid Element { get; set; } = null!;
    /// <summary>起動中の点(標準は円、画像を指定したときは四角形に画像を貼る)</summary>
    public Shape Dot { get; set; } = null!;
    public ScaleTransform Scale { get; set; } = null!;
    public TranslateTransform Bounce { get; set; } = null!;

    public double CurScale { get; set; } = 1.0;
    public double CellLeft { get; set; }
    public double CellWidth { get; set; }

    /// <summary>0→1 で現れ、1→0 で消える(幅のアニメーション用)。</summary>
    public double Grow { get; set; } = 1.0;
    public double TargetGrow { get; set; } = 1.0;
    public bool Removing { get; set; }
    /// <summary>最小化アニメーションが終わるまで見えないようにする。</summary>
    public bool Hidden { get; set; }
    public DateTime Born { get; } = DateTime.UtcNow;

    public bool Running { get; set; }
    public bool Launching { get; set; }
    public DateTime LaunchStart { get; set; }

    // ウィンドウ情報
    public IntPtr Hwnd { get; set; }
    public List<WinInfo> Windows { get; set; } = new();
}
