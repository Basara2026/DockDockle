using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DockDockle;

internal static class ShellHelper
{
    /// <summary>.lnk のリンク先を取得する。</summary>
    public static bool TryResolveShortcut(string lnkPath, out string target) =>
        TryResolveShortcut(lnkPath, out target, out _, out _);

    /// <summary>.lnk のリンク先・引数・作業フォルダーを取得する。</summary>
    public static bool TryResolveShortcut(string lnkPath, out string target, out string arguments, out string workingDir)
    {
        target = "";
        arguments = "";
        workingDir = "";
        try
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            if (t == null) return false;
            dynamic sh = Activator.CreateInstance(t)!;
            dynamic lnk = sh.CreateShortcut(lnkPath);
            target = (string)lnk.TargetPath ?? "";
            arguments = (string)lnk.Arguments ?? "";
            workingDir = (string)lnk.WorkingDirectory ?? "";
            return target.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static void CreateShortcut(string lnkPath, string targetExe, string workingDir)
    {
        var t = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("WScript.Shell not available");
        dynamic sh = Activator.CreateInstance(t)!;
        dynamic lnk = sh.CreateShortcut(lnkPath);
        lnk.TargetPath = targetExe;
        lnk.WorkingDirectory = workingDir;
        lnk.Description = "DockDockle";
        lnk.Save();
    }
}

internal static class IconLoader
{
    private static readonly Dictionary<string, ImageSource> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static ImageSource? _placeholder;

    // ファン表示用: ファイルごとのアイコン。パス + サイズで探し、更新日時・サイズが変わっていたら読み直す
    private static readonly Dictionary<string, (long Stamp, ImageSource Image)> FileCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Queue<string> FileCacheOrder = new();
    private static readonly object FileCacheLock = new();
    private const int FileCacheMax = 256;

    /// <summary>取得に失敗したときの代わりの画像(別スレッドから使う前に、UI スレッドで作っておく)</summary>
    public static ImageSource PlaceholderImage => Placeholder();

    public static bool IsPlaceholder(ImageSource img) => ReferenceEquals(img, _placeholder);

    public static bool TryGetCached(string path, long stamp, int size, out ImageSource image)
    {
        lock (FileCacheLock)
        {
            if (FileCache.TryGetValue(path + "|" + size, out var e) && e.Stamp == stamp)
            {
                image = e.Image;
                return true;
            }
        }
        image = null!;
        return false;
    }

    public static void PutCached(string path, long stamp, int size, ImageSource image)
    {
        string key = path + "|" + size;
        lock (FileCacheLock)
        {
            if (!FileCache.ContainsKey(key)) FileCacheOrder.Enqueue(key);
            FileCache[key] = (stamp, image);
            // 多くなりすぎたら、古いものから 1/4 を捨てる
            if (FileCache.Count > FileCacheMax)
            {
                int drop = FileCacheMax / 4;
                while (drop-- > 0 && FileCacheOrder.Count > 0) FileCache.Remove(FileCacheOrder.Dequeue());
            }
        }
    }

    public static ImageSource Load(string path, int size = 256, bool useCache = true)
    {
        string key = path + "|" + size;
        if (useCache && Cache.TryGetValue(key, out var cached)) return cached;

        ImageSource? img = null;
        try { img = FromShell(path, size); } catch { }
        img ??= Placeholder();
        if (useCache) Cache[key] = img;
        return img;
    }

    /// <summary>指定した画像ファイル(PNG など)を読み込む。失敗時は null。</summary>
    public static ImageSource? LoadFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bi.UriSource = new Uri(path, UriKind.Absolute);
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource? FromShell(string path, int size)
    {
        Guid iid = typeof(NativeMethods.IShellItemImageFactory).GUID;
        NativeMethods.SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory);
        try
        {
            int hr = factory.GetImage(new NativeMethods.SIZE { cx = size, cy = size }, NativeMethods.SIIGBF_ICONONLY, out IntPtr hbm);
            if (hr != 0 || hbm == IntPtr.Zero) return null;
            try
            {
                BitmapSource src = Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return TrimSmallIcon(src);
            }
            finally
            {
                NativeMethods.DeleteObject(hbm);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(factory);
        }
    }

    /// <summary>
    /// 小さいアイコンしか持たないソフトは、大きな画像の中央に小さく描かれて返ってくる。
    /// その場合は実際に描かれている部分だけを切り出し、表示時に拡大されるようにする。
    /// </summary>
    private static BitmapSource TrimSmallIcon(BitmapSource src)
    {
        try
        {
            int w = src.PixelWidth, h = src.PixelHeight;
            if (w < 48 || h < 48) return src;

            BitmapSource conv = src.Format == PixelFormats.Bgra32 ? src : new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            int stride = w * 4;
            var px = new byte[stride * h];
            conv.CopyPixels(px, stride, 0);

            // 外周(枠のような薄い線)は無視して、はっきり描かれている範囲を探す
            int mx = (int)(w * 0.03), my = (int)(h * 0.03);
            int minX = w, minY = h, maxX = -1, maxY = -1;
            for (int y = my; y < h - my; y++)
            {
                int row = y * stride;
                for (int x = mx; x < w - mx; x++)
                {
                    if (px[row + x * 4 + 3] < 80) continue;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
            if (maxX < 0) return src;

            int side = Math.Max(maxX - minX + 1, maxY - minY + 1);
            if (side >= w * 0.55) return src; // 通常のアイコンはそのまま

            int pad = Math.Max(2, (int)(side * 0.06));
            int box = Math.Min(side + pad * 2, Math.Min(w, h));
            int cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;
            int x0 = Math.Clamp(cx - box / 2, 0, w - box);
            int y0 = Math.Clamp(cy - box / 2, 0, h - box);
            var cropped = new CroppedBitmap(src, new Int32Rect(x0, y0, box, box));
            cropped.Freeze();
            return cropped;
        }
        catch
        {
            return src;
        }
    }

    private static ImageSource Placeholder()
    {
        if (_placeholder != null) return _placeholder;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x88)), null, new Rect(16, 16, 224, 224), 48, 48);
        }
        var rtb = new RenderTargetBitmap(256, 256, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        _placeholder = rtb;
        return rtb;
    }
}

internal static class ThemeHelper
{
    /// <summary>タスクバー側のテーマがライトかどうか(取得できなければダーク)。</summary>
    public static bool IsLight()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int i && i != 0;
        }
        catch
        {
            return false;
        }
    }
}

internal static class StartupHelper
{
    private static string LinkPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "DockDockle.lnk");

    public static bool IsEnabled => File.Exists(LinkPath);

    public static void SetEnabled(bool enabled)
    {
        try
        {
            if (enabled)
            {
                string exe = Environment.ProcessPath ?? "";
                if (exe.Length == 0) return;
                ShellHelper.CreateShortcut(LinkPath, exe, Path.GetDirectoryName(exe) ?? "");
            }
            else if (File.Exists(LinkPath))
            {
                File.Delete(LinkPath);
            }
        }
        catch
        {
        }
    }
}
