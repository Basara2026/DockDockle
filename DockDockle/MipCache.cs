using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace DockDockle;

/// <summary>
/// ウィンドウ画像のミップマップ(縮小画像の列)を、画像と一緒に覚えておく。
/// 最小化の瞬間(時間に余裕がない)ではなく、画像を撮ったとき(別スレッド)に作っておくため。
/// </summary>
internal static class MipCache
{
    internal sealed class Chain
    {
        public List<(byte[] Data, int W, int H)> Levels { get; } = new();
    }

    private static readonly ConditionalWeakTable<BitmapSource, Chain> Table = new();

    /// <param name="level0">BGRA(または BGRX)の画素列</param>
    public static Chain Build(byte[] level0, int w, int h)
    {
        var chain = new Chain();
        chain.Levels.Add((level0, w, h));
        int cw = w, ch = h;
        while (cw > 1 || ch > 1)
        {
            int nw = Math.Max(1, cw / 2), nh = Math.Max(1, ch / 2);
            var prev = chain.Levels[^1].Data;
            var dst = new byte[nw * nh * 4];
            for (int y = 0; y < nh; y++)
            {
                int y0 = Math.Min(ch - 1, y * 2), y1 = Math.Min(ch - 1, y * 2 + 1);
                for (int x = 0; x < nw; x++)
                {
                    int x0 = Math.Min(cw - 1, x * 2), x1 = Math.Min(cw - 1, x * 2 + 1);
                    int o = (y * nw + x) * 4;
                    int i00 = (y0 * cw + x0) * 4, i01 = (y0 * cw + x1) * 4, i10 = (y1 * cw + x0) * 4, i11 = (y1 * cw + x1) * 4;
                    for (int c = 0; c < 4; c++)
                        dst[o + c] = (byte)((prev[i00 + c] + prev[i01 + c] + prev[i10 + c] + prev[i11 + c] + 2) >> 2);
                }
            }
            chain.Levels.Add((dst, nw, nh));
            cw = nw;
            ch = nh;
        }
        return chain;
    }

    public static void Attach(BitmapSource image, Chain chain) => Table.AddOrUpdate(image, chain);

    public static bool TryGet(BitmapSource image, out Chain? chain) => Table.TryGetValue(image, out chain);
}
