namespace DockDockle;

/// <summary>
/// macOS の「ランプ」型ジニーエフェクトの曲線。メッシュの頂点(tx, ty = ウィンドウ内の位置 0..1)が、
/// 進み具合 p(0..1)のときにどこへ動くかを返す。
/// 前半(p が 0〜0.3): ウィンドウの下端が Dock に向かって伸びながら、アイコンの幅まで絞られて首ができる。
/// 後半(p が 0.3〜1): 絞られた形のまま、全体が Dock のアイコンへ吸い込まれる。横にはゆるい S 字のうねりが付く。
/// (Windhawk の「MacOS Minimize Animation」Mod の Modern ジニーの計算式を参考にしている。)
/// </summary>
internal static class GenieLamp
{
    public readonly record struct Geo(double X, double Y, double W, double H);

    private const double Split = 0.3;

    /// <summary>ターゲットがウィンドウの下側にあるときの計算。</summary>
    private static void Below(double tx, double ty, double p, Geo w, Geo i, out double ox, out double oy)
    {
        double k = p <= Split ? p / Split : 1.0;
        double j = p > Split ? (p - Split) / (1.0 - Split) : 0.0;

        double expandHeight = i.Y - w.Y - w.H;
        double fullHeight = (i.Y - w.Y) - expandHeight * (1.0 - k);
        double height = fullHeight - j * fullHeight;

        double y = ty * height;
        double x = tx * i.W
                 + tx * (w.W - i.W) * (1.0 - j) * (1.0 - ty)
                 + tx * (w.W - i.W) * (1.0 - k) * ty;

        double offsetX = (i.X - w.X) * (y / (fullHeight + 0.1)) * k + (i.X - w.X) * j;
        double offsetY = i.Y - w.Y - height - expandHeight * (1.0 - k);

        double effectX = Math.Sin(((height - y) / fullHeight) * 2.0 * Math.PI + Math.PI)
                         * (w.X + w.W * tx - (i.X + i.W * tx)) / 7.0 * k;

        ox = w.X + x + offsetX + effectX;
        oy = w.Y + y + offsetY;
    }

    /// <summary>
    /// 頂点の位置(画面座標)。ターゲットがウィンドウより上にあるときは、上下を反転させた空間で計算して戻す。
    /// ty は画面上での位置(0 = 上側、1 = 下側)。
    /// </summary>
    public static void Vertex(double tx, double ty, double p, Geo w, Geo i, out double ox, out double oy)
    {
        if (i.Y + i.H * 0.5 >= w.Y + w.H * 0.5)
        {
            Below(tx, ty, p, w, i, out ox, out oy);
            return;
        }

        var wm = new Geo(w.X, -(w.Y + w.H), w.W, w.H);
        var im = new Geo(i.X, -(i.Y + i.H), i.W, i.H);
        Below(tx, 1.0 - ty, p, wm, im, out ox, out double yM);
        oy = -yM;
    }
}
