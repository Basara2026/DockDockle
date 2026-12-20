using System.Windows;
using System.Windows.Media.Imaging;

namespace DockDockle;

/// <summary>最小化・復元アニメーションの描画役(Direct3D 版と WPF 版で共通)。</summary>
internal interface IGenieRenderer
{
    bool IsPlaying { get; }

    /// <param name="snap">ウィンドウの画像</param>
    /// <param name="from">ウィンドウの範囲(DIP、画面座標)</param>
    /// <param name="target">Dock のアイコン中心(DIP、画面座標)。毎フレーム取得する</param>
    /// <param name="reverse">true で Dock からウィンドウへ広がる(復元)</param>
    bool Play(BitmapSource snap, Rect from, Func<Point> target, DockPosition pos, bool reverse, double ms, Action? done);

    void Close();
}
