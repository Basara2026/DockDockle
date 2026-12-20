/*
 * DockDockleHookHost32.exe
 *
 * 32 ビット版のフック(DockDockleHook32.dll)を設定して、DockDockle が終わるまで待つ小さな常駐ソフト。
 * 64 ビットの DockDockle 本体は 32 ビットのプロセスにフックできないため、これが代わりに行う。
 * 使い方: DockDockleHookHost32.exe <DockDockle のプロセス ID>
 * DockDockle が終了すると、自分も終了してフックを外す。
 */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

static DWORD ParsePid(const wchar_t *s)
{
    DWORD v = 0;
    while (*s == L' ') s++;
    while (*s >= L'0' && *s <= L'9') { v = v * 10 + (DWORD)(*s - L'0'); s++; }
    return v;
}

static int HostMain(const wchar_t *cmd)
{
    wchar_t path[MAX_PATH];
    DWORD n, pid;
    wchar_t *slash;
    HMODULE dll;
    HOOKPROC proc;
    HHOOK hook;
    HANDLE parent;
    HANDLE mutex;
    MSG msg;

    /* 二重起動しない */
    mutex = CreateMutexW(NULL, TRUE, L"Local\\DockDockleHookHost32");
    if (mutex && GetLastError() == ERROR_ALREADY_EXISTS) return 0;

    pid = ParsePid(cmd);
    parent = pid ? OpenProcess(SYNCHRONIZE, FALSE, pid) : NULL;

    n = GetModuleFileNameW(NULL, path, MAX_PATH);
    if (n == 0 || n >= MAX_PATH) return 1;
    slash = path + n;
    while (slash > path && *slash != L'\\') slash--;
    slash[1] = 0;
    lstrcatW(path, L"DockDockleHook32.dll");

    dll = LoadLibraryW(path);
    if (!dll) return 2;
    proc = (HOOKPROC)GetProcAddress(dll, "DockHookProc");
    if (!proc) return 3;
    hook = SetWindowsHookExW(WH_CALLWNDPROC, proc, dll, 0);
    if (!hook) return 4;

    for (;;)
    {
        DWORD r;
        if (parent)
        {
            r = MsgWaitForMultipleObjects(1, &parent, FALSE, INFINITE, QS_ALLINPUT);
            if (r == WAIT_OBJECT_0) break;            /* DockDockle が終了した */
        }
        else
        {
            r = MsgWaitForMultipleObjects(0, NULL, FALSE, INFINITE, QS_ALLINPUT);
        }
        while (PeekMessageW(&msg, NULL, 0, 0, PM_REMOVE))
        {
            if (msg.message == WM_QUIT) goto done;
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }
done:
    UnhookWindowsHookEx(hook);
    FreeLibrary(dll);
    return 0;
}

#if defined(_MSC_VER) || defined(DOCKDOCKLE_MSVC_STYLE)
/* Visual Studio でのビルド: 通常の wWinMain(コマンドラインは実行ファイル名を除いたもの) */
int WINAPI wWinMain(HINSTANCE inst, HINSTANCE prev, LPWSTR cmd, int show)
{
    (void)inst; (void)prev; (void)show;
    return HostMain(cmd ? cmd : L"");
}
#else
/* C ランタイムを使わない MinGW ビルド用に、エントリーポイントを自前で用意する(コマンドラインの 1 つ目 = 実行ファイル名を飛ばす) */
void WINAPI HostEntry(void)
{
    const wchar_t *p = GetCommandLineW();
    if (*p == L'"') { p++; while (*p && *p != L'"') p++; if (*p) p++; }
    else { while (*p && *p != L' ') p++; }
    ExitProcess((UINT)HostMain(p));
}
#endif
