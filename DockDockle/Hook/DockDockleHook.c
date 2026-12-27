/*
 * DockDockleHook.dll
 *
 * WH_CALLWNDPROC のグローバルフック用 DLL。全プロセスの GUI スレッドに読み込まれる。
 * ウィンドウに WM_SYSCOMMAND(SC_MINIMIZE) が届いたとき、ウィンドウが実際に最小化される「前」に
 * DockDockle へ通知し、DockDockle が最小化アニメーションの最初の 1 コマを画面に出し終わるまで待つ。
 * (待っている間、ウィンドウはまだ画面に表示されたまま。これで、最小化の瞬間に空白が出ない。)
 *
 * 全プロセスに読み込まれるので、できるだけ小さく・安全に作る(C ランタイムを使わない)。
 *   - 通知先が見つからない / 応答がない場合は、何もせずそのまま通す(最長でも TIMEOUT_MS で戻る)
 *   - 最小化できないウィンドウ・子ウィンドウ・すでに最小化中のウィンドウは無視する
 *   - DockDockle 自身のプロセスは無視する
 */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

/*
 * ビルド: Visual Studio(DockDockle.sln に含まれる DockDockleHook64 / DockDockleHook32 プロジェクト)でビルドする。
 * MSVC では、エクスポート名を DockDockleHook.def で指定する(32 ビットでも装飾なしの "DockHookProc" になる)。
 */
#if defined(_MSC_VER) || defined(DOCKDOCKLE_MSVC_STYLE)
#define HOOK_EXPORT
#else
#define HOOK_EXPORT __declspec(dllexport)
#endif

#define SINK_WINDOW_NAME  L"DockDockleHookSink"
#define MESSAGE_NAME      L"DockDockle.MinimizeStarting"
#define TIMEOUT_MS        400
#define MAX_BUSY          16

static UINT g_msg;                    /* RegisterWindowMessage の値(プロセスごとに 1 回) */
static HWND g_sink;                   /* DockDockle の受信用ウィンドウ(見つけたら覚える) */
static volatile LONG g_busy[MAX_BUSY];/* 通知中のスレッド ID(同じスレッドからの再入を防ぐ) */

static BOOL EnterBusy(DWORD tid)
{
    int i;
    for (i = 0; i < MAX_BUSY; i++)
        if ((DWORD)g_busy[i] == tid) return FALSE;          /* すでに通知中(再入) */
    for (i = 0; i < MAX_BUSY; i++)
        if (InterlockedCompareExchange(&g_busy[i], (LONG)tid, 0) == 0) return TRUE;
    return FALSE;
}

static void LeaveBusy(DWORD tid)
{
    int i;
    for (i = 0; i < MAX_BUSY; i++)
        if ((DWORD)g_busy[i] == tid) { InterlockedExchange(&g_busy[i], 0); return; }
}

static HWND FindSink(void)
{
    HWND h = g_sink;
    if (h && IsWindow(h)) return h;
    h = FindWindowExW(HWND_MESSAGE, NULL, NULL, SINK_WINDOW_NAME);
    g_sink = h;
    return h;
}

static void OnMinimize(HWND hwnd)
{
    LONG_PTR style;
    DWORD tid, dockPid = 0;
    HWND sink;
    DWORD_PTR result = 0;

    if (!IsWindow(hwnd) || IsIconic(hwnd)) return;
    style = GetWindowLongPtrW(hwnd, GWL_STYLE);
    if (!(style & WS_VISIBLE) || !(style & WS_MINIMIZEBOX) || (style & WS_CHILD)) return;
    if (GetAncestor(hwnd, GA_ROOT) != hwnd) return;

    sink = FindSink();
    if (!sink) return;
    GetWindowThreadProcessId(sink, &dockPid);
    if (dockPid == GetCurrentProcessId()) return;           /* DockDockle 自身のウィンドウ */

    if (g_msg == 0)
    {
        g_msg = RegisterWindowMessageW(MESSAGE_NAME);
        if (g_msg == 0) return;
    }

    tid = GetCurrentThreadId();
    if (!EnterBusy(tid)) return;
    /* DockDockle が画像を取ってアニメーションの最初の 1 コマを出すまで、ここで待つ */
    SendMessageTimeoutW(sink, g_msg, (WPARAM)hwnd, 0, SMTO_ABORTIFHUNG | SMTO_NORMAL, TIMEOUT_MS, &result);
    LeaveBusy(tid);
}

HOOK_EXPORT LRESULT CALLBACK DockHookProc(int code, WPARAM wParam, LPARAM lParam)
{
    if (code == HC_ACTION && lParam)
    {
        const CWPSTRUCT *c = (const CWPSTRUCT *)lParam;
        if (c->message == WM_SYSCOMMAND && (c->wParam & 0xFFF0) == SC_MINIMIZE)
            OnMinimize(c->hwnd);
    }
    return CallNextHookEx(NULL, code, wParam, lParam);
}

BOOL WINAPI DllMain(HINSTANCE inst, DWORD reason, LPVOID reserved)
{
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(inst);
    return TRUE;
}

/* ------------------------------------------------------------------
 * システムトレイ: タスクバー(Explorer)のスレッドだけに設定するフック。
 *  - アプリの Shell_NotifyIcon がタスクバーへ送る WM_COPYDATA(dwData = 1)を、DockDockle へ写して送る。
 *  - DockDockle からの依頼(dwData = TRAY_REQUEST)で、アイコンの持ち主へ Explorer の中からクリックを送る。
 * ------------------------------------------------------------------ */
#define TRAY_SINK_NAME    L"DockDockleTraySink"
#define TRAY_REQUEST      0x44445452

typedef struct
{
    unsigned long long hwnd;
    unsigned int message, pad;
    unsigned long long wParam;
    long long lParam;
} TRAY_CLICK;

HOOK_EXPORT LRESULT CALLBACK TrayHookProc(int code, WPARAM wParam, LPARAM lParam)
{
    if (code == HC_ACTION && lParam)
    {
        const CWPSTRUCT *c = (const CWPSTRUCT *)lParam;
        if (c->message == WM_COPYDATA && c->lParam)
        {
            const COPYDATASTRUCT *cds = (const COPYDATASTRUCT *)c->lParam;
            if (cds->dwData == 1 || cds->dwData == TRAY_REQUEST)
            {
                HWND sink = FindWindowExW(HWND_MESSAGE, NULL, NULL, TRAY_SINK_NAME);
                if (sink && cds->dwData == 1)
                {
                    DWORD_PTR result = 0;
                    SendMessageTimeoutW(sink, WM_COPYDATA, (WPARAM)c->hwnd, c->lParam, SMTO_ABORTIFHUNG, 200, &result);
                }
                else if (sink && (HWND)c->wParam == sink && cds->cbData == sizeof(TRAY_CLICK) && cds->lpData)
                {
                    const TRAY_CLICK *k = (const TRAY_CLICK *)cds->lpData;
                    if (k->message >= WM_USER)
                        PostMessageW((HWND)(ULONG_PTR)k->hwnd, k->message, (WPARAM)k->wParam, (LPARAM)k->lParam);
                }
            }
        }
    }
    return CallNextHookEx(NULL, code, wParam, lParam);
}
