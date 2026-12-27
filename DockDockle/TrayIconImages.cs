using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DockDockle;

public enum TrayIconSource
{
    Default,    // アプリ全体: 変更なし / 状態ごと: アプリ全体の設定と同じ
    Original,   // 状態ごと: 元のアイコンのまま
    Exe,        // 実行ファイルのアイコン
    Image,      // PNG / ICO ファイル
}

public sealed class TrayIconRule
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TrayIconSource Source { get; set; }
    public string Path { get; set; } = "";
    public int Index { get; set; }

    public TrayIconRule Clone() => new() { Source = Source, Path = Path, Index = Index };
}

public sealed class TrayAppRule
{
    public TrayIconRule All { get; set; } = new();
    /// <summary>状態(画像のハッシュ)ごとの指定</summary>
    public Dictionary<string, TrayIconRule> States { get; set; } = new();

    public TrayAppRule Clone() => new() { All = All.Clone(), States = States.ToDictionary(p => p.Key, p => p.Value.Clone()) };
}

/// <summary>トレイアイコンを、指定された高解像度の画像に置き換える。</summary>
internal static class TrayIconImages
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIconsW(string file, int index, int cx, int cy, IntPtr[]? icons, uint[]? ids, uint count, uint flags);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int PickIconDlg(IntPtr owner, StringBuilder path, int length, ref int index);

    private static readonly Dictionary<string, ImageSource?> Cache = new();

    public static void ClearCache() => Cache.Clear();

    /// <summary>表示する画像と、置き換えたかどうか。</summary>
    public static (ImageSource Image, bool Replaced) Resolve(TrayIconInfo icon)
    {
        if (App.Settings.TrayIconRules.TryGetValue(icon.ExePath.ToLowerInvariant(), out var app))
        {
            var rule = app.States.TryGetValue(icon.Hash, out var s) && s.Source != TrayIconSource.Default ? s : app.All;
            if (Load(rule) is { } replaced) return (replaced, true);
        }
        return (icon.Icon!, false);
    }

    /// <summary>指定の画像を読み込む。指定がない・読めないときは null。</summary>
    public static ImageSource? Load(TrayIconRule rule)
    {
        if (rule.Source is not (TrayIconSource.Exe or TrayIconSource.Image) || rule.Path.Length == 0) return null;
        string key = $"{rule.Source}|{rule.Path}|{rule.Index}";
        if (Cache.TryGetValue(key, out var cached)) return cached;
        ImageSource? image = null;
        try
        {
            if (File.Exists(rule.Path))
                image = rule.Source == TrayIconSource.Exe ? FromExe(rule.Path, rule.Index) : FromFile(rule.Path);
        }
        catch (Exception ex)
        {
            AppLog.Write("tray: image load failed: " + ex.Message);
        }
        return Cache[key] = image;
    }

    private static ImageSource? FromExe(string path, int index)
    {
        var icons = new IntPtr[1];
        var ids = new uint[1];
        if (PrivateExtractIconsW(path, index, 256, 256, icons, ids, 1, 0) == 0 || icons[0] == IntPtr.Zero) return null;
        try
        {
            var bmp = Imaging.CreateBitmapSourceFromHIcon(icons[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bmp.Freeze();
            return bmp;
        }
        finally
        {
            NativeMethods.DestroyIcon(icons[0]);
        }
    }

    /// <summary>PNG はそのまま、ICO はいちばん解像度の高い画像を使う。</summary>
    private static ImageSource? FromFile(string path)
    {
        using var stream = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames
            .OrderByDescending(f => f.PixelWidth * f.PixelHeight)
            .ThenByDescending(f => f.Format.BitsPerPixel)
            .FirstOrDefault();
        frame?.Freeze();
        return frame;
    }

    /// <summary>実行ファイル内のアイコンが複数あるときは、Windows の「アイコンの変更」の画面で選ぶ。キャンセルなら null。</summary>
    public static int? PickExeIcon(Window owner, string path, int current)
    {
        uint count = PrivateExtractIconsW(path, 0, 0, 0, null, null, 0, 0);
        if (count <= 1) return 0;
        var buffer = new StringBuilder(path, 1024);
        int index = current;
        return PickIconDlg(new WindowInteropHelper(owner).Handle, buffer, buffer.Capacity, ref index) != 0 ? index : null;
    }
}
