using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DockDockle;

/// <summary>Dock の背景・区切り線・起動中の点に使う、ユーザー指定の PNG 画像の読み込み。</summary>
internal static class CustomImages
{
    private static readonly Dictionary<string, (DateTime Time, BitmapSource Image)> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<BitmapSource, BitmapSource> Rotated = new();
    private static readonly Dictionary<(BitmapSource, int), BitmapSource> RotatedBy = new();

    /// <summary>PNG 画像を読み込む。未指定・PNG 以外・読み込めないときは null(標準の見た目にする)。</summary>
    public static BitmapSource? Load(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            if (!File.Exists(path)) return null;
            var time = File.GetLastWriteTimeUtc(path);
            if (Cache.TryGetValue(path, out var c) && c.Time == time) return c.Image;

            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;   // ファイルを開いたままにしない
            bi.UriSource = new Uri(path);
            bi.EndInit();
            bi.Freeze();
            if (bi.PixelWidth <= 0 || bi.PixelHeight <= 0) return null;
            Cache[path] = (time, bi);
            return bi;
        }
        catch (Exception ex)
        {
            AppLog.Write($"custom image load failed: {path}: {ex.Message}");
            return null;
        }
    }

    /// <summary>時計回りに angle 度(90 の倍数)回転する。0 なら、そのまま返す。</summary>
    public static BitmapSource Rotate(BitmapSource src, int angle)
    {
        angle = ((angle % 360) + 360) % 360;
        if (angle == 0) return src;
        if (RotatedBy.TryGetValue((src, angle), out var r)) return r;
        var t = new TransformedBitmap(src, new RotateTransform(angle));
        t.Freeze();
        RotatedBy[(src, angle)] = t;
        return t;
    }

    /// <summary>縦向きの Dock 用に、時計回りに 90 度回転する(横の画像の「左」が「上」になる)。</summary>
    public static BitmapSource Rotate90(BitmapSource src)
    {
        if (Rotated.TryGetValue(src, out var r)) return r;
        var t = new TransformedBitmap(src, new RotateTransform(90));
        t.Freeze();
        Rotated[src] = t;
        return t;
    }
}
