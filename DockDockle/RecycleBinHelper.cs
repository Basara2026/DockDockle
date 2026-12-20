using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DockDockle;

/// <summary>ごみ箱を Dock の項目として扱うための処理。</summary>
internal static class RecycleBinHelper
{
    /// <summary>Dock の項目として保存するパス(ShellExecute でごみ箱を開ける名前)</summary>
    public const string ItemPath = "shell:RecycleBinFolder";
    public const string DisplayName = "ごみ箱";
    private const string Clsid = "{645FF040-5081-101B-9F08-00AA002F954E}";
    /// <summary>シェルの名前空間でのごみ箱のパース名</summary>
    public const string ShellParsingName = "::" + Clsid;

    public static bool IsRecycleBin(string? path) =>
        string.Equals(path, ItemPath, StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- 状態

    // 64 ビット版の SHQUERYRBINFO は、cbSize の後ろに 4 バイトの詰め物があり、全体で 24 バイト。
    // (32 ビット版の 20 バイトで渡すと cbSize の検査に失敗し、状態を取得できない)
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct SHQUERYRBINFO
    {
        [FieldOffset(0)] public int cbSize;
        [FieldOffset(8)] public long i64Size;
        [FieldOffset(16)] public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    /// <summary>ごみ箱の中の項目数。取得できなければ -1。</summary>
    public static long GetItemCount()
    {
        try
        {
            var info = new SHQUERYRBINFO { cbSize = 24 };
            return SHQueryRecycleBin(null, ref info) == 0 ? info.i64NumItems : -1;
        }
        catch
        {
            return -1;
        }
    }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct SHELLFLAGSTATE
    {
        public uint Flags;   // bit 2: fNoConfirmRecycle
    }

    [DllImport("shell32.dll")]
    private static extern void SHGetSettings(ref SHELLFLAGSTATE lpsfs, uint dwMask);

    /// <summary>Windows の「ごみ箱のプロパティ」で、削除の確認ダイアログを表示しない設定になっているか。</summary>
    public static bool ConfirmDisabledInWindows()
    {
        try
        {
            const uint SSF_NOCONFIRMRECYCLE = 0x8000;
            var st = new SHELLFLAGSTATE();
            SHGetSettings(ref st, SSF_NOCONFIRMRECYCLE);
            return (st.Flags & (1u << 2)) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>ごみ箱を空にする。noConfirm = true のときは Windows の確認ダイアログを出さない(確認は呼び出し側で行う)。</summary>
    public static void Empty(IntPtr owner, bool noConfirm = false)
    {
        const uint SHERB_NOCONFIRMATION = 0x1;
        try { SHEmptyRecycleBin(owner, null, noConfirm ? SHERB_NOCONFIRMATION : 0); } catch { }
    }

    // ---------------------------------------------------------------- 削除(ごみ箱へ移動)

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCT lpFileOp);

    /// <summary>ファイル・フォルダーをごみ箱へ移動する(完全に削除はしない)。</summary>
    public static bool DeleteToRecycleBin(IEnumerable<string> paths, IntPtr owner)
    {
        var list = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (list.Count == 0) return false;
        try
        {
            const uint FO_DELETE = 3;
            const ushort FOF_ALLOWUNDO = 0x40;
            const ushort FOF_WANTNUKEWARNING = 0x4000;
            var op = new SHFILEOPSTRUCT
            {
                hwnd = owner,
                wFunc = FO_DELETE,
                pFrom = string.Join("\0", list) + "\0",   // 区切りは \0、末尾は \0\0(文字列自身の終端と合わせて)
                pTo = null,
                fFlags = (ushort)(FOF_ALLOWUNDO | FOF_WANTNUKEWARNING),
            };
            return SHFileOperationW(ref op) == 0 && !op.fAnyOperationsAborted;
        }
        catch
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- アイコン(空 / ごみあり)

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIcons(string szFileName, int nIconIndex, int cxIcon, int cyIcon,
        IntPtr[] phicon, uint[] piconid, uint nIcons, uint flags);

    /// <summary>
    /// ごみ箱のアイコン。Windows の設定(デスクトップアイコンの変更を含む)に登録されている
    /// 「空」「いっぱい」のアイコンを読み込む。取得できなければ null。
    /// </summary>
    public static ImageSource? LoadIcon(bool full, int size = 256)
    {
        try
        {
            string name = full ? "full" : "empty";
            string? spec = ReadIconSpec(@"Software\Microsoft\Windows\CurrentVersion\Explorer\CLSID\" + Clsid + @"\DefaultIcon", Registry.CurrentUser, name)
                        ?? ReadIconSpec(@"CLSID\" + Clsid + @"\DefaultIcon", Registry.ClassesRoot, name);
            if (spec == null) return null;

            int comma = spec.LastIndexOf(',');
            string file = Environment.ExpandEnvironmentVariables((comma > 0 ? spec[..comma] : spec).Trim().Trim('"'));
            int index = 0;
            if (comma > 0) int.TryParse(spec[(comma + 1)..].Trim(), out index);

            var icons = new IntPtr[1];
            var ids = new uint[1];
            uint n = PrivateExtractIcons(file, index, size, size, icons, ids, 1, 0);
            if (n < 1 || icons[0] == IntPtr.Zero) return null;
            try
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(icons[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            finally
            {
                NativeMethods.DestroyIcon(icons[0]);
            }
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadIconSpec(string subKey, RegistryKey root, string valueName)
    {
        try
        {
            using var key = root.OpenSubKey(subKey);
            if (key == null) return null;
            var v = key.GetValue(valueName) as string;
            if (string.IsNullOrWhiteSpace(v)) v = key.GetValue(null) as string;
            return string.IsNullOrWhiteSpace(v) ? null : v;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>ごみ箱のアイコン(取得できなければシェルから取得)。</summary>
    public static ImageSource LoadIconOrShell(bool full) =>
        LoadIcon(full) ?? IconLoader.Load(ShellParsingName, 256, useCache: false);
}
