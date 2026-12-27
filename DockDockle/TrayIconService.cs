using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DockDockle;

/// <summary>タスクバーのシステムトレイアイコン 1 つ分。</summary>
internal sealed class TrayIconInfo
{
    public string Key = "";
    public IntPtr Hwnd;
    public uint Uid, Callback, Version, State;
    public Guid Guid;
    public IntPtr SourceIcon;
    public ImageSource? Icon;
    public string Tip = "";
    public string Png = "", Hash = "";   // 画像の保存用と、状態を見分ける値
    public string ExePath = "";
    public long Order;

    public bool IsStateHidden => (State & 1) != 0;   // NIS_HIDDEN

    public string Name
    {
        get
        {
            var tip = Tip.Replace("\r\n", "\n").Replace('\r', '\n').Trim();   // 改行も含めて全文
            return tip.Length > 0 ? tip : Path.GetFileNameWithoutExtension(ExePath) is { Length: > 0 } n ? n : "トレイアイコン";
        }
    }
}

/// <summary>
/// システムトレイアイコンの受信と操作。
/// DockDockleHook64.dll の TrayHookProc をタスクバー(Explorer)のスレッドに設定し、
/// アプリが Shell_NotifyIcon でタスクバーへ送る内容を写しとして受け取る。
/// クリックは、タスクバーと同じメッセージを Explorer の中からアプリへ送る。
/// </summary>
internal sealed class TrayIconService : IDisposable
{
    private const string SinkName = "DockDockleTraySink";   // DLL 側と同じ名前
    private const int WM_COPYDATA = 0x004A;
    private const long RequestSignature = 0x44445452;      // DLL 側と同じ値
    private const int WH_CALLWNDPROC = 4;
    private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    private const uint NIF_MESSAGE = 0x01, NIF_ICON = 0x02, NIF_TIP = 0x04, NIF_STATE = 0x08, NIF_GUID = 0x20;

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Request
    {
        public long Hwnd;
        public uint Message, Pad;
        public long WParam, LParam;
    }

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
    private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string className, string? title);
    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint pid);
    [DllImport("user32.dll")]
    private static extern IntPtr CopyIcon(IntPtr icon);
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr wParam, ref COPYDATASTRUCT lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

    private readonly record struct Setting(string Exe, uint? Uid, Guid Guid, bool Promoted);

    private readonly Dictionary<string, TrayIconInfo> _icons = new();
    private List<Setting> _settings = new();
    private DateTime _settingsRead = DateTime.MinValue, _checked = DateTime.MinValue, _saved = DateTime.MinValue;
    private bool _changed;
    private HwndSource? _sink;
    private IntPtr _dll, _hook, _tray;
    private uint _trayThread;
    private long _order;

    public bool Start()
    {
        LoadCache();
        string dll = Path.Combine(AppContext.BaseDirectory, "DockDockleHook64.dll");
        if (!File.Exists(dll))
        {
            AppLog.Write("tray: DockDockleHook64.dll not found");
            return false;
        }
        _sink = new HwndSource(new HwndSourceParameters(SinkName, 0, 0)
        {
            ParentWindow = new IntPtr(-3),   // HWND_MESSAGE
            WindowStyle = 0,
        });
        _sink.AddHook(SinkProc);
        _dll = LoadLibraryW(dll);
        if (_dll == IntPtr.Zero) return false;
        Attach();
        return true;
    }

    /// <summary>タスクバーにフックする(Explorer が再起動したら、付け直す)。</summary>
    private void Attach()
    {
        IntPtr tray = IntPtr.Zero;
        uint thread = 0;
        for (IntPtr h = FindWindowExW(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", null); h != IntPtr.Zero;
             h = FindWindowExW(IntPtr.Zero, h, "Shell_TrayWnd", null))
        {
            uint t = NativeMethods.GetWindowThreadProcessId(h, out uint pid);
            if (!string.Equals(Path.GetFileName(ProcessHelper.GetProcessPath(pid)), "explorer.exe", StringComparison.OrdinalIgnoreCase)) continue;
            tray = h;
            thread = t;
            break;
        }
        if (tray == _tray && thread == _trayThread && (_hook != IntPtr.Zero || tray == IntPtr.Zero)) return;

        Flush();
        if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
        _icons.Clear();
        (_tray, _trayThread) = (tray, thread);
        if (tray == IntPtr.Zero) return;

        IntPtr proc = GetProcAddress(_dll, "TrayHookProc");
        if (proc == IntPtr.Zero)
        {
            AppLog.Write("tray: TrayHookProc not found (DockDockleHook64.dll is old)");
            return;
        }
        _hook = SetWindowsHookExW(WH_CALLWNDPROC, proc, _dll, thread);
        AppLog.Write($"tray: hook={(_hook != IntPtr.Zero)} error={Marshal.GetLastWin32Error()}");
        if (_hook == IntPtr.Zero) return;
        Restore();
        // 起動済みのアプリに、アイコンの再登録を依頼する
        PostMessageW(new IntPtr(0xFFFF), RegisterWindowMessageW("TaskbarCreated"), IntPtr.Zero, IntPtr.Zero);
    }

    private IntPtr SinkProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_COPYDATA) return IntPtr.Zero;
        handled = true;
        try
        {
            var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
            if (cds.dwData.ToInt64() != 1 || cds.cbData < 32 || cds.cbData > 4096) return IntPtr.Zero;
            var data = new byte[Math.Max(cds.cbData, 964)];
            Marshal.Copy(cds.lpData, data, 0, cds.cbData);
            Receive(data);
        }
        catch (Exception ex)
        {
            AppLog.Write("tray: receive failed: " + ex.Message);
        }
        return new IntPtr(1);
    }

    /// <summary>署名(4) + 命令(4) + NOTIFYICONDATA(ハンドルは 32 ビット)。</summary>
    private void Receive(byte[] d)
    {
        uint U(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(offset));
        const int N = 8;
        uint command = U(4);
        var hwnd = new IntPtr((int)U(N + 4));
        uint uid = U(N + 8), flags = U(N + 12);
        var guid = (flags & NIF_GUID) != 0 ? new Guid(d.AsSpan(N + 936, 16)) : Guid.Empty;
        string key = guid != Guid.Empty ? guid.ToString() : $"{hwnd.ToInt64()}:{uid}";
        _icons.TryGetValue(key, out var icon);

        if (command == NIM_DELETE)
        {
            _changed |= _icons.Remove(key);
            return;
        }
        if (command == NIM_SETVERSION)
        {
            if (icon != null)
            {
                icon.Version = U(N + 800);
                Remember(icon);
            }
            return;
        }
        if (command != NIM_ADD && command != NIM_MODIFY) return;

        if (icon == null)
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            _icons[key] = icon = new TrayIconInfo
            {
                Key = key, Uid = uid, Guid = guid, Order = ++_order,
                ExePath = ProcessHelper.GetProcessPath(pid) ?? "",
            };
            // 起動済みのアプリは、番号を含まない更新だけが届くことがあるので、前に受け取った値を使う
            if (CacheKey(icon) is { } ck && _cache.TryGetValue(ck, out var saved))
                (icon.Callback, icon.Version) = (saved.Callback, saved.Version);
        }
        icon.Hwnd = hwnd;
        if ((flags & NIF_MESSAGE) != 0)
        {
            icon.Callback = U(N + 16);
            Remember(icon);
        }
        if ((flags & NIF_TIP) != 0)
        {
            var tip = Encoding.Unicode.GetString(d, N + 24, 256);
            int end = tip.IndexOf('\0');
            icon.Tip = end < 0 ? tip : tip[..end];
        }
        if ((flags & NIF_STATE) != 0)
        {
            uint mask = U(N + 284);
            icon.State = (icon.State & ~mask) | (U(N + 280) & mask);
        }
        if ((flags & NIF_ICON) != 0)
        {
            var source = new IntPtr((int)U(N + 20));
            icon.SourceIcon = source;
            icon.Icon = ToImage(source);
            (icon.Png, icon.Hash) = TrayStore.Encode(icon.Icon);
            TrayStore.AddState(icon.ExePath, icon.Hash, icon.Png, icon.Tip);
        }
        _changed = true;
    }

    private static ImageSource? ToImage(IntPtr hIcon)
    {
        if (hIcon == IntPtr.Zero) return null;
        IntPtr copy = CopyIcon(hIcon);   // アプリがすぐに破棄しても残るよう、写しを作る
        if (copy == IntPtr.Zero) return null;
        try
        {
            var bmp = Imaging.CreateBitmapSourceFromHIcon(copy, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            NativeMethods.DestroyIcon(copy);
        }
    }

    /// <summary>タスクバーに表示されているアイコン(非表示の分は含まない)。</summary>
    public List<TrayIconInfo> Visible()
    {
        var now = DateTime.UtcNow;
        if ((now - _checked).TotalSeconds >= 2)
        {
            _checked = now;
            Attach();
            foreach (var key in _icons.Where(p => !IsWindow(p.Value.Hwnd)).Select(p => p.Key).ToList()) _icons.Remove(key);
        }
        if ((now - _settingsRead).TotalSeconds >= 2)
        {
            _settingsRead = now;
            _settings = ReadSettings();
        }
        AddOwnIcon();
        if ((now - _saved).TotalSeconds >= 5)
        {
            _saved = now;
            Flush();
        }
        return Usable().Where(IsPromoted).ToList();
    }

    /// <summary>タスクバーで非表示(「^」の中)になっているアイコン。Visible() の後に呼ぶ。</summary>
    public List<TrayIconInfo> Hidden() => Usable().Where(i => !IsPromoted(i)).ToList();

    /// <summary>
    /// DockDockle 自身のアイコンは直接登録する。自分で Shell_NotifyIcon を呼んでいる間は、
    /// タスクバーからの写しを受け取れないことがあるため。
    /// </summary>
    private void AddOwnIcon()
    {
        if (TrayIcon.Current is not { } own) return;
        string key = $"{own.Handle.ToInt64()}:1";
        if (_icons.ContainsKey(key)) return;
        var mine = _icons[key] = new TrayIconInfo
        {
            Key = key, Hwnd = own.Handle, Uid = 1, Callback = own.CallbackMessage,
            Tip = own.Tip, ExePath = Environment.ProcessPath ?? "",
            Icon = ToImage(own.IconHandle), Order = ++_order,
        };
        (mine.Png, mine.Hash) = TrayStore.Encode(mine.Icon);
        TrayStore.AddState(mine.ExePath, mine.Hash, mine.Png, mine.Tip);
    }

    // ---------------------------------------------------------------- 再起動後の表示

    /// <summary>保存したアイコンのうち、持ち主のウィンドウがまだあるものを戻す。</summary>
    private void Restore()
    {
        foreach (var s in TrayStore.Data.Icons)
        {
            var hwnd = new IntPtr(s.Hwnd);
            if (!IsWindow(hwnd)) continue;
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            // 同じ番号のウィンドウが別のアプリのものになっていないか確かめる
            if (!string.Equals(ProcessHelper.GetProcessPath(pid), s.ExePath, StringComparison.OrdinalIgnoreCase)) continue;
            string key = s.Guid != Guid.Empty ? s.Guid.ToString() : $"{s.Hwnd}:{s.Uid}";
            if (_icons.ContainsKey(key)) continue;
            _icons[key] = new TrayIconInfo
            {
                Key = key, Hwnd = hwnd, Uid = s.Uid, Callback = s.Callback, Version = s.Version, State = s.State,
                Guid = s.Guid, Tip = s.Tip, ExePath = s.ExePath, Png = s.Png, Hash = s.Hash,
                Icon = TrayStore.Decode(s.Png), Order = ++_order,
            };
        }
    }

    private void Flush()
    {
        if (_changed)
        {
            _changed = false;
            IntPtr own = TrayIcon.Current?.Handle ?? IntPtr.Zero;
            TrayStore.Data.Icons = _icons.Values.Where(i => i.Hwnd != own).OrderBy(i => i.Order).Select(i => new TraySavedIcon
            {
                Hwnd = i.Hwnd.ToInt64(), Uid = i.Uid, Callback = i.Callback, Version = i.Version, State = i.State,
                Guid = i.Guid, Tip = i.Tip, ExePath = i.ExePath, Png = i.Png, Hash = i.Hash,
            }).ToList();
            TrayStore.Dirty = true;
        }
        if (TrayStore.Dirty) TrayStore.Save();
    }

    public TrayIconInfo? Find(string key) => _icons.GetValueOrDefault(key);

    private IEnumerable<TrayIconInfo> Usable() =>
        _icons.Values.Where(i => i.Icon != null && i.Callback != 0 && !i.IsStateHidden).OrderBy(i => i.Order);

    // ---------------------------------------------------------------- 受け取った値の保存

    private sealed record Cached(uint Callback, uint Version);

    private Dictionary<string, Cached> _cache = new();
    private static string CachePath => Path.Combine(AppContext.BaseDirectory, "tray-cache.json");

    private static string? CacheKey(TrayIconInfo i) => i.ExePath.Length == 0 ? null
        : $"{i.ExePath.ToLowerInvariant()}|{(i.Guid != Guid.Empty ? i.Guid.ToString() : i.Uid.ToString())}";

    private void LoadCache()
    {
        try
        {
            if (File.Exists(CachePath))
                _cache = JsonSerializer.Deserialize<Dictionary<string, Cached>>(File.ReadAllText(CachePath)) ?? new();
        }
        catch (Exception ex)
        {
            AppLog.Write("tray: cache read failed: " + ex.Message);
        }
    }

    /// <summary>クリックの送り先の番号とバージョンを、次回の起動のために保存する(変わったときだけ)。</summary>
    private void Remember(TrayIconInfo i)
    {
        if (i.Callback == 0 || CacheKey(i) is not { } key) return;
        var value = new Cached(i.Callback, i.Version);
        if (_cache.TryGetValue(key, out var old) && old == value) return;
        _cache[key] = value;
        try
        {
            File.WriteAllText(CachePath, JsonSerializer.Serialize(_cache));
        }
        catch (Exception ex)
        {
            AppLog.Write("tray: cache write failed: " + ex.Message);
        }
    }

    /// <summary>Windows の設定「その他のシステム トレイ アイコン」でオンになっているか。</summary>
    private bool IsPromoted(TrayIconInfo i)
    {
        foreach (var s in _settings)
        {
            bool match = i.Guid != Guid.Empty
                ? s.Guid == i.Guid
                : s.Guid == Guid.Empty && (s.Uid == null || s.Uid == i.Uid)
                  && string.Equals(s.Exe, i.ExePath, StringComparison.OrdinalIgnoreCase);
            if (match) return s.Promoted;
        }
        return false;
    }

    private static List<Setting> ReadSettings()
    {
        var list = new List<Setting>();
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
            if (root == null) return list;
            foreach (var name in root.GetSubKeyNames())
            {
                using var k = root.OpenSubKey(name);
                if (k == null) continue;
                Guid.TryParse(k.GetValue("IconGuid") as string, out var guid);
                uint? uid = k.GetValue("UID") is int n ? unchecked((uint)n) : null;
                list.Add(new Setting(Expand(k.GetValue("ExecutablePath") as string ?? ""), uid, guid,
                    k.GetValue("IsPromoted") is int p && p != 0));
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("tray: settings read failed: " + ex.Message);
        }
        return list;
    }

    /// <summary>"{既知フォルダーの GUID}\..." の形のパスを、実際のパスにする。</summary>
    private static string Expand(string path)
    {
        if (path.Length < 38 || path[0] != '{' || !Guid.TryParse(path[..38], out var id)) return path;
        if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var p) != 0) return path;
        try { return Marshal.PtrToStringUni(p) + path[38..]; }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    // ---------------------------------------------------------------- 操作

    public void MouseMove(TrayIconInfo i) => Send(i, 0x0200);
    public void LeftDown(TrayIconInfo i, bool doubleClick) => Send(i, doubleClick ? 0x0203u : 0x0201u, allow: true);

    public void LeftUp(TrayIconInfo i)
    {
        Send(i, 0x0202, allow: true);
        if (i.Version >= 3) Send(i, 0x0400 /* NIN_SELECT */, allow: true);
    }

    public void RightClick(TrayIconInfo i)
    {
        Send(i, 0x0204, allow: true);
        Send(i, 0x0205, allow: true);
        if (i.Version >= 3) Send(i, 0x007B /* WM_CONTEXTMENU */, allow: true);
    }

    private void Send(TrayIconInfo i, uint ev, bool allow = false)
    {
        if (_hook == IntPtr.Zero || _sink == null || i.Callback < 0x400 || !IsWindow(i.Hwnd)) return;
        if (allow)
        {
            NativeMethods.GetWindowThreadProcessId(i.Hwnd, out uint pid);
            AllowSetForegroundWindow(pid);
        }
        long wParam = i.Uid, lParam = ev;
        if (i.Version >= 4)
        {
            NativeMethods.GetCursorPos(out var pt);
            wParam = (pt.X & 0xFFFF) | ((long)(pt.Y & 0xFFFF) << 16);
            lParam = (ev & 0xFFFF) | ((long)(i.Uid & 0xFFFF) << 16);
        }
        var request = new Request { Hwnd = i.Hwnd.ToInt64(), Message = i.Callback, WParam = wParam, LParam = lParam };
        var handle = GCHandle.Alloc(request, GCHandleType.Pinned);
        try
        {
            var cds = new COPYDATASTRUCT
            {
                dwData = new IntPtr(RequestSignature),
                cbData = Marshal.SizeOf<Request>(),
                lpData = handle.AddrOfPinnedObject(),
            };
            SendMessageTimeoutW(_tray, WM_COPYDATA, _sink.Handle, ref cds, 0x0002 /* SMTO_ABORTIFHUNG */, 200, out _);
        }
        finally
        {
            handle.Free();
        }
    }

    public void Dispose()
    {
        Flush();
        if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
        if (_tray != IntPtr.Zero) PostMessageW(_tray, 0 /* WM_NULL: DLL を早く解放させる */, IntPtr.Zero, IntPtr.Zero);
        if (_dll != IntPtr.Zero) FreeLibrary(_dll);
        _dll = IntPtr.Zero;
        _sink?.Dispose();
        _sink = null;
        _icons.Clear();
    }
}
