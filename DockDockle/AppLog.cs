using System.IO;

namespace DockDockle;

/// <summary>設定の DebugLog が true のときだけ、実行ファイルと同じフォルダの DockDockle.log に記録する。</summary>
internal static class AppLog
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            if (!App.Settings.DebugLog) return;
            lock (Gate)
            {
                File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "DockDockle.log"),
                    $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch
        {
        }
    }
}
