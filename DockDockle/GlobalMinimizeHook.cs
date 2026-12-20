using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace DockDockle;

/// <summary>
/// 全プロセスへのフック(WH_CALLWNDPROC のグローバルフック)で、最小化の「直前」に通知を受ける。
/// 最小化(WM_SYSCOMMAND の SC_MINIMIZE)が届いたとき、各アプリの中で動く DockDockleHook64.dll / DockDockleHook32.dll が、
/// ここにある受信用ウィンドウへメッセージを送って待つ。ここでアニメーションの最初の 1 コマを画面に出してから
/// 応答を返すので、ウィンドウが消える前にアニメーションの画像が重なり、空白(ちらつき)が出ない。
///  - 64 ビットのアプリ: この本体が DockDockleHook64.dll をフックする
///  - 32 ビットのアプリ: DockDockleHookHost32.exe が DockDockleHook32.dll をフックする(本体は 32 ビットにフックできないため)
/// 管理者権限で動いているアプリには、DockDockle も管理者権限で起動しないとフックできない。
/// </summary>
internal sealed class GlobalMinimizeHook : IDisposable
{
    private const string SinkName = "DockDockleHookSink";            // DLL 側と同じ名前
    private const string MessageName = "DockDockle.MinimizeStarting"; // DLL 側と同じ名前
    private const int WH_CALLWNDPROC = 4;
    private static readonly IntPtr HwndMessage = new(-3);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll")]
    private static extern bool FreeLibrary(IntPtr module);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, IntPtr proc, IntPtr module, uint threadId);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);

    private readonly uint _message = RegisterWindowMessageW(MessageName);
    private HwndSource? _sink;
    private IntPtr _dll, _hook;
    private Process? _host32;

    /// <summary>最小化が始まるウィンドウを受け取る。true を返すと「アニメーションを始めた」、false は「何もしない」。</summary>
    public Func<IntPtr, bool>? Handler { get; set; }

    public string? Error { get; private set; }

    public bool Start()
    {
        string dir = AppContext.BaseDirectory;
        string dll64 = Path.Combine(dir, "DockDockleHook64.dll");
        string dll32 = Path.Combine(dir, "DockDockleHook32.dll");
        string host32 = Path.Combine(dir, "DockDockleHookHost32.exe");
        if (!File.Exists(dll64))
        {
            Error = "DockDockleHook64.dll が見つかりません(ソリューションのビルドで作られます。Visual Studio の「C++ によるデスクトップ開発」が必要)";
            return false;
        }

        try
        {
            // ストアアプリ(AppContainer)のプロセスにも読み込めるよう、読み取りを許可しておく
            GrantAppPackageAccess(dll64, dll32);

            _sink = new HwndSource(new HwndSourceParameters(SinkName, 0, 0)
            {
                ParentWindow = HwndMessage,   // メッセージ専用ウィンドウ(画面には出ない)
                WindowStyle = 0,
            });
            _sink.AddHook(SinkProc);

            _dll = LoadLibraryW(dll64);
            if (_dll == IntPtr.Zero) throw new InvalidOperationException("LoadLibrary " + Marshal.GetLastWin32Error());
            IntPtr proc = GetProcAddress(_dll, "DockHookProc");
            if (proc == IntPtr.Zero) throw new InvalidOperationException("DockHookProc が見つかりません");
            _hook = SetWindowsHookExW(WH_CALLWNDPROC, proc, _dll, 0);
            if (_hook == IntPtr.Zero) throw new InvalidOperationException("SetWindowsHookEx " + Marshal.GetLastWin32Error());

            if (File.Exists(host32) && File.Exists(dll32))
            {
                _host32 = Process.Start(new ProcessStartInfo(host32, Environment.ProcessId.ToString())
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
            }
            AppLog.Write($"global hook started (host32={(_host32 != null)})");
            return true;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            AppLog.Write("global hook failed: " + ex.Message);
            Dispose();
            return false;
        }
    }

    private IntPtr SinkProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)msg != _message) return IntPtr.Zero;
        handled = true;
        try
        {
            return Handler?.Invoke(wParam) == true ? new IntPtr(1) : IntPtr.Zero;
        }
        catch (Exception ex)
        {
            AppLog.Write("hook handler failed: " + ex.Message);
            return IntPtr.Zero;
        }
    }

    private static void GrantAppPackageAccess(params string[] files)
    {
        _ = Task.Run(() =>
        {
            foreach (var f in files)
            {
                if (!File.Exists(f)) continue;
                try
                {
                    using var p = Process.Start(new ProcessStartInfo("icacls.exe",
                        $"\"{f}\" /grant *S-1-15-2-1:(RX) *S-1-15-2-2:(RX)")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    });
                    p?.WaitForExit(3000);
                }
                catch
                {
                }
            }
        });
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
        if (_dll != IntPtr.Zero)
        {
            FreeLibrary(_dll);
            _dll = IntPtr.Zero;
        }
        try
        {
            if (_host32 != null && !_host32.HasExited) _host32.Kill();
        }
        catch
        {
        }
        _host32 = null;
        _sink?.Dispose();
        _sink = null;
    }
}
