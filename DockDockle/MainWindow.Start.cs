using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using Microsoft.Win32;

namespace DockDockle;

// エクスプローラーの右クリックメニューに、スタートボタンの機能を追加する
public partial class MainWindow
{
    [DllImport("user32.dll")]
    private static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);

    private const byte VK_LWIN = 0x5B;

    /// <summary>Windows キーを押して離す。key を指定すると Win+key。</summary>
    private static void SendWinKey(char key = '\0')
    {
        const uint extended = 1, up = 2;
        keybd_event(VK_LWIN, 0, extended, IntPtr.Zero);
        if (key != '\0')
        {
            keybd_event((byte)key, 0, 0, IntPtr.Zero);
            keybd_event((byte)key, 0, up, IntPtr.Zero);
        }
        keybd_event(VK_LWIN, 0, extended | up, IntPtr.Zero);
    }

    /// <summary>エクスプローラーの項目か(本体、そのショートカット、ストアアプリ形式の指定)。</summary>
    private static bool IsExplorerItem(DockItemView v)
    {
        if (v.IsRecycleBin || v.IsFolder) return false;
        static bool Named(string path, string name) =>
            string.Equals(System.IO.Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase);
        return Named(v.ExePath, "explorer.exe") || Named(v.Setting.Path, "explorer.exe")
            || Named(v.Setting.Path, "File Explorer.lnk") || Named(v.Setting.Path, "エクスプローラー.lnk")
            || v.Setting.Path.EndsWith("Microsoft.Windows.Explorer", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>右クリックメニューの下に、「スタート」と Win+X と同じ項目を足す。</summary>
    private void AddStartItems(ContextMenu menu)
    {
        // 「_」の次の文字がアクセスキーになる(MI は「_」をそのまま表示するので使わない)
        void Add(ItemsControl parent, string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            parent.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        // メニューが閉じた後でないと、開いたスタートメニューがすぐ閉じることがある
        Add(menu, "スタート", () => Dispatcher.BeginInvoke(() => SendWinKey(), System.Windows.Threading.DispatcherPriority.Background));
        Add(menu, "通知センター", () => Dispatcher.BeginInvoke(() => SendWinKey('N'), System.Windows.Threading.DispatcherPriority.Background));
        Add(menu, "クイック設定", () => Dispatcher.BeginInvoke(() => SendWinKey('A'), System.Windows.Threading.DispatcherPriority.Background));
        menu.Items.Add(new Separator());
        Add(menu, "インストールされているアプリ(_P)", () => Run("ms-settings:appsfeatures"));
        Add(menu, "電源オプション(_O)", () => Run("ms-settings:powersleep"));
        Add(menu, "イベント ビューアー(_V)", () => Run("eventvwr.msc"));
        Add(menu, "システム(_Y)", () => Run("ms-settings:about"));
        Add(menu, "デバイス マネージャー(_M)", () => Run("devmgmt.msc"));
        Add(menu, "ネットワーク接続(_W)", () => Run("ms-settings:network"));
        Add(menu, "ディスクの管理(_K)", () => Run("diskmgmt.msc"));
        Add(menu, "コンピューターの管理(_G)", () => Run("compmgmt.msc"));
        Add(menu, "ターミナル(_I)", () => Terminal(false));
        Add(menu, "ターミナル (管理者)(_A)", () => Terminal(true));
        menu.Items.Add(new Separator());
        Add(menu, "タスク マネージャー(_T)", () => Run("taskmgr.exe"));
        Add(menu, "設定(_N)", () => Run("ms-settings:"));
        Add(menu, "エクスプローラー(_E)", () => Run("explorer.exe"));
        Add(menu, "検索(_S)", () => SendWinKey('S'));
        Add(menu, "ファイル名を指定して実行(_R)", () => SendWinKey('R'));
        menu.Items.Add(new Separator());

        var power = new MenuItem { Header = "シャットダウンまたはサインアウト(_U)" };
        Add(power, "サインアウト(_I)", () => Run("shutdown.exe", "/l", hidden: true));
        Add(power, "スリープ(_S)", () => SetSuspendState(false, false, false));
        Add(power, "シャットダウン(_U)", () => Run("shutdown.exe", FastStartup() ? "/s /hybrid /t 0" : "/s /t 0", hidden: true));
        Add(power, "再起動(_R)", () => Run("shutdown.exe", "/r /t 0", hidden: true));
        menu.Items.Add(power);
        Add(menu, "デスクトップ(_D)", () => SendWinKey('D'));

    }

    [DllImport("powrprof.dll")]
    private static extern bool SetSuspendState(bool hibernate, bool force, bool disableWakeEvent);

    /// <summary>高速スタートアップが有効なら、スタートメニューのシャットダウンと同じ方法にする。</summary>
    private static bool FastStartup() =>
        Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled", 0) is int on && on != 0;

    private static void Terminal(bool admin)
    {
        if (!Run("wt.exe", verb: admin ? "runas" : null)) Run("powershell.exe", verb: admin ? "runas" : null);
    }

    private static bool Run(string file, string arguments = "", string? verb = null, bool hidden = false)
    {
        try
        {
            var info = new ProcessStartInfo(file, arguments)
            {
                UseShellExecute = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            if (verb != null) info.Verb = verb;
            if (hidden) info.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(info)?.Dispose();
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return true;   // UAC の確認でキャンセルした
        }
        catch (Exception ex)
        {
            AppLog.Write($"start menu: {file} failed: {ex.Message}");
            return false;
        }
    }
}
