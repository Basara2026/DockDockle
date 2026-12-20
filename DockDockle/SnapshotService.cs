using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DockDockle;

internal sealed class WindowSnapshot
{
    public BitmapSource Image { get; init; } = null!;
    /// <summary>画像が写している範囲(px、画面座標)</summary>
    public Rect RectPx { get; init; }
    public DateTime Time { get; init; }
    /// <summary>ウィンドウ枠(影・見えない境界)と見える範囲との差。復元位置の補正に使う</summary>
    public double InsetL { get; init; }
    public double InsetT { get; init; }
    public double InsetR { get; init; }
    public double InsetB { get; init; }
}

internal static class SnapshotService
{
    private const uint PW_RENDERFULLCONTENT = 2;
    private const uint SRCCOPY = 0x00CC0020;
    private const int HALFTONE = 4;

    /// <summary>
    /// ウィンドウの現在の見た目を取得する(最小化中・取得失敗時は null)。
    /// </summary>
    /// <param name="screenCopy">
    /// true: 画面からコピーする。ウィンドウに再描画を要求しないので点滅しない。前面にあるウィンドウ用。
    ///       透過ウィンドウ(Dock など)は CAPTUREBLT を付けないので写り込まない。
    /// false: PrintWindow で取得する。前面でないウィンドウでも取れるが、古い作りのソフトは
    ///       再描画を行って画面が一瞬ちらつくため、最小化の直前など単発の用途に限る。
    /// </param>
    public static WindowSnapshot? Capture(IntPtr hwnd, bool screenCopy = false)
    {
        IntPtr screen = IntPtr.Zero, dc1 = IntPtr.Zero, bmp1 = IntPtr.Zero, old1 = IntPtr.Zero;
        IntPtr dc2 = IntPtr.Zero, bmp2 = IntPtr.Zero, old2 = IntPtr.Zero;
        try
        {
            if (NativeMethods.IsIconic(hwnd)) return null;
            if (!NativeMethods.GetWindowRect(hwnd, out var wr)) return null;

            // 画面コピーのときは、影や見えない境界を除いた「見えている範囲」を写す
            var r = wr;
            if (screenCopy
                && NativeMethods.DwmGetWindowAttributeRect(hwnd, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS, out var fb,
                       Marshal.SizeOf<NativeMethods.RECT>()) == 0
                && fb.Right - fb.Left > 40 && fb.Bottom - fb.Top > 30)
            {
                r = fb;
            }

            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            if (w < 80 || h < 40 || w > 8192 || h > 8192) return null;

            screen = NativeMethods.GetDC(IntPtr.Zero);
            dc1 = NativeMethods.CreateCompatibleDC(screen);
            bmp1 = NativeMethods.CreateCompatibleBitmap(screen, w, h);
            old1 = NativeMethods.SelectObject(dc1, bmp1);

            if (screenCopy)
            {
                if (!NativeMethods.BitBlt(dc1, 0, 0, w, h, screen, r.Left, r.Top, SRCCOPY)) return null;
            }
            else if (!NativeMethods.PrintWindow(hwnd, dc1, PW_RENDERFULLCONTENT))
            {
                return null;
            }

            double sc = Math.Min(1.0, 1280.0 / w);
            int tw = Math.Max(1, (int)(w * sc)), th = Math.Max(1, (int)(h * sc));
            IntPtr readBmp = bmp1;
            if (tw != w)
            {
                dc2 = NativeMethods.CreateCompatibleDC(screen);
                bmp2 = NativeMethods.CreateCompatibleBitmap(screen, tw, th);
                old2 = NativeMethods.SelectObject(dc2, bmp2);
                NativeMethods.SetStretchBltMode(dc2, HALFTONE);
                if (!NativeMethods.StretchBlt(dc2, 0, 0, tw, th, dc1, 0, 0, w, h, SRCCOPY)) return null;
                NativeMethods.SelectObject(dc2, old2);
                old2 = IntPtr.Zero;
                readBmp = bmp2;
            }
            NativeMethods.SelectObject(dc1, old1);
            old1 = IntPtr.Zero;

            var bi = new NativeMethods.BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                biWidth = tw,
                biHeight = -th,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };
            var pixels = new byte[tw * th * 4];
            if (NativeMethods.GetDIBits(screen, readBmp, 0, (uint)th, pixels, ref bi, 0) == 0) return null;

            // 真っ黒(取得失敗)ならスナップショットなし扱い
            bool any = false;
            int step = Math.Max(4, pixels.Length / 256 / 4 * 4);
            for (int i = 0; i + 2 < pixels.Length; i += step)
            {
                if (pixels[i] != 0 || pixels[i + 1] != 0 || pixels[i + 2] != 0) { any = true; break; }
            }
            if (!any) return null;

            var bs = BitmapSource.Create(tw, th, 96, 96, PixelFormats.Bgr32, null, pixels, tw * 4);
            bs.Freeze();
            // 最小化の瞬間に時間がかからないよう、ミップマップをここ(別スレッド)で作っておく
            try { MipCache.Attach(bs, MipCache.Build(pixels, tw, th)); } catch { }
            return new WindowSnapshot
            {
                Image = bs,
                RectPx = new Rect(r.Left, r.Top, w, h),
                Time = DateTime.UtcNow,
                InsetL = r.Left - wr.Left,
                InsetT = r.Top - wr.Top,
                InsetR = wr.Right - r.Right,
                InsetB = wr.Bottom - r.Bottom,
            };
        }
        catch
        {
            return null;
        }
        finally
        {
            if (old1 != IntPtr.Zero && dc1 != IntPtr.Zero) NativeMethods.SelectObject(dc1, old1);
            if (old2 != IntPtr.Zero && dc2 != IntPtr.Zero) NativeMethods.SelectObject(dc2, old2);
            if (bmp1 != IntPtr.Zero) NativeMethods.DeleteObject(bmp1);
            if (bmp2 != IntPtr.Zero) NativeMethods.DeleteObject(bmp2);
            if (dc1 != IntPtr.Zero) NativeMethods.DeleteDC(dc1);
            if (dc2 != IntPtr.Zero) NativeMethods.DeleteDC(dc2);
            if (screen != IntPtr.Zero) NativeMethods.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    /// <summary>復元後のウィンドウ位置(px)。最大化に戻る場合は最小化前のスナップショットの範囲を使う。</summary>
    public static Rect RestoreRectPx(IntPtr hwnd, WindowSnapshot snap)
    {
        var wp = new NativeMethods.WINDOWPLACEMENT { length = Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>() };
        if (NativeMethods.GetWindowPlacement(hwnd, ref wp) && (wp.flags & 2) == 0) // WPF_RESTORETOMAXIMIZED
        {
            var n = wp.rcNormalPosition;
            double nw = n.Right - n.Left - snap.InsetL - snap.InsetR;
            double nh = n.Bottom - n.Top - snap.InsetT - snap.InsetB;
            if (nw > 50 && nh > 30)
                return new Rect(n.Left + snap.InsetL, n.Top + snap.InsetT, nw, nh);
        }
        return snap.RectPx;
    }
}
