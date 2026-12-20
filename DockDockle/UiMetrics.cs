using System.Windows;

namespace DockDockle;

internal static class UiMetrics
{
    /// <summary>説明文・バージョン表示などの小さい文字: Windows のメッセージフォントのサイズ - 1pt(1pt = 96/72 DIP)</summary>
    public static double SmallFontSize => Math.Max(6, SystemFonts.MessageFontSize - 96.0 / 72.0);
}
