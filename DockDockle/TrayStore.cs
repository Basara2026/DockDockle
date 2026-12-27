using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DockDockle;

/// <summary>DockDockle の再起動後も表示できるように保存する、アイコン 1 つ分。</summary>
internal sealed class TraySavedIcon
{
    public long Hwnd { get; set; }
    public uint Uid { get; set; }
    public uint Callback { get; set; }
    public uint Version { get; set; }
    public uint State { get; set; }
    public Guid Guid { get; set; }
    public string Tip { get; set; } = "";
    public string ExePath { get; set; } = "";
    public string Png { get; set; } = "";
    public string Hash { get; set; } = "";
}

/// <summary>アプリのアイコンの状態(見た目)1 つ分。</summary>
internal sealed class TrayState
{
    public string Hash { get; set; } = "";
    public string Png { get; set; } = "";
    /// <summary>その状態を最初に見たときのツールチップ(どの状態かを見分けるため)</summary>
    public string Tip { get; set; } = "";
}

internal sealed class TrayAppData
{
    public string Path { get; set; } = "";
    public List<TrayState> States { get; set; } = new();
}

internal sealed class TrayData
{
    public List<TraySavedIcon> Icons { get; set; } = new();
    public Dictionary<string, TrayAppData> Apps { get; set; } = new();
}

/// <summary>取得したトレイアイコンの情報(実行ファイルと同じフォルダーの tray-icons.json)。</summary>
internal static class TrayStore
{
    private const int MaxStates = 32;   // アニメーションするアイコンで増え続けないようにする
    private static string FilePath => Path.Combine(AppContext.BaseDirectory, "tray-icons.json");
    private static TrayData? _data;
    public static bool Dirty { get; set; }

    public static TrayData Data
    {
        get
        {
            if (_data != null) return _data;
            try
            {
                if (File.Exists(FilePath)) _data = JsonSerializer.Deserialize<TrayData>(File.ReadAllText(FilePath));
            }
            catch (Exception ex)
            {
                AppLog.Write("tray: store read failed: " + ex.Message);
            }
            return _data ??= new TrayData();
        }
    }

    public static void Save()
    {
        try
        {
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Data));
            Dirty = false;
        }
        catch (Exception ex)
        {
            AppLog.Write("tray: store write failed: " + ex.Message);
        }
    }

    public static void AddState(string exePath, string hash, string png, string tip)
    {
        if (exePath.Length == 0 || hash.Length == 0) return;
        string key = exePath.ToLowerInvariant();
        if (!Data.Apps.TryGetValue(key, out var app)) Data.Apps[key] = app = new TrayAppData { Path = exePath };
        if (app.States.Any(s => s.Hash == hash)) return;
        if (app.States.Count >= MaxStates)
        {
            // 画像を指定していない、いちばん古い状態を忘れる
            App.Settings.TrayIconRules.TryGetValue(key, out var rule);
            int old = app.States.FindIndex(s => rule == null || !rule.States.ContainsKey(s.Hash));
            app.States.RemoveAt(Math.Max(0, old));
        }
        app.States.Add(new TrayState { Hash = hash, Png = png, Tip = tip });
        Dirty = true;
    }

    /// <summary>画像を PNG(Base64)にして、内容を表すハッシュも返す。</summary>
    public static (string Png, string Hash) Encode(ImageSource? image)
    {
        if (image is not BitmapSource source) return ("", "");
        var bgra = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
        bgra.CopyPixels(pixels, bgra.PixelWidth * 4, 0);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bgra));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return (Convert.ToBase64String(stream.ToArray()), Convert.ToHexString(SHA1.HashData(pixels)));
    }

    public static ImageSource? Decode(string png)
    {
        if (png.Length == 0) return null;
        try
        {
            using var stream = new MemoryStream(Convert.FromBase64String(png));
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = stream;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
