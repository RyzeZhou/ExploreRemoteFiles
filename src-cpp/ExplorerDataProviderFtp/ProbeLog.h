/**************************************************************************
    ProbeLog.h - debug logging for Explorer RemoteFS.

    日志位置：%LOCALAPPDATA%\ExplorerRemoteFs\logs\remotefs-debug.log
    （2026-09-16 改：早先硬写 C:\temp\remotefs-debug.log，那是开发机的路径，
     装到别人机器上不能这么干 —— 见 MILESTONES 的安装包清单。
     取不到 LOCALAPPDATA 时退回 %TEMP%；再失败就静默关闭日志：
     它只是诊断，绝不能影响资源管理器里的任何功能。）

    Performance notes (2026-09-02):
    - The old implementation opened+closed the file on EVERY call. High-
      frequency probes ([ATTR], BindToObject) fired dozens of times per
      Explorer enumeration on the UI thread, so a refresh after a mutation
      became a file-IO storm that froze Explorer (44 MB logs).
    - Now: one FILE* stays open, writes are serialized with a critical
      section, and the log self-truncates past 4 MB.
    - Keep high-frequency probe sites out of the hot paths; reserve this
      log for command-level events ([FTP]/[BRIDGE]/[DBLCLK]/[BG]).
**************************************************************************/
#pragma once

#include <windows.h>
#include <shlobj.h>
#include <strsafe.h>
#include <stdio.h>
#include <io.h>       // _open_osfhandle / _close / _O_APPEND
#include <fcntl.h>
#include <stdarg.h>
#include <share.h>

// 计算日志全路径（只算一次）。返回空串表示拿不到可用路径。
inline const wchar_t *ProbeLogPath()
{
    static wchar_t s_path[MAX_PATH] = {};
    static bool s_done = false;
    if (s_done) return s_path;
    s_done = true;

    wchar_t dir[MAX_PATH] = {};
    if (SUCCEEDED(SHGetFolderPathW(NULL, CSIDL_LOCAL_APPDATA, NULL, 0, dir)))
    {
        StringCchCatW(dir, MAX_PATH, L"\\ExplorerRemoteFs\\logs");
        CreateDirectoryW(dir, NULL);   // 已存在时返回 FALSE，正常情况，忽略
        StringCchCatW(dir, MAX_PATH, L"\\remotefs-debug.log");
        StringCchCopyW(s_path, MAX_PATH, dir);
        return s_path;
    }

    DWORD n = GetTempPathW(MAX_PATH, dir);
    if (n > 0 && n < MAX_PATH - 20)
    {
        StringCchCatW(dir, MAX_PATH, L"remotefs-debug.log");
        StringCchCopyW(s_path, MAX_PATH, dir);
    }
    return s_path;
}

inline CRITICAL_SECTION &ProbeLogCs()
{
    static CRITICAL_SECTION cs = {};
    static bool init = false;
    if (!init) { InitializeCriticalSection(&cs); init = true; }
    return cs;
}

// 日志句柄放在可被别处访问的位置：设置里点「删除日志」时，本进程要能主动关掉它，
// 否则文件一直被 explorer 攥着，"删除"就只能报占用（2026-10-17）。
inline FILE **ProbeLogFileSlot()
{
    static FILE *f = NULL;
    return &f;
}

// 打开方式必须显式带 FILE_SHARE_DELETE：UCRT 的 _SH_DENYNO 映射里并没有它，
// 于是别的进程既删不掉也改不了名 —— 这就是"退出 ERF 服务程序还是被锁"的一半原因。
inline FILE *OpenSharedLogFile(const wchar_t *path, bool truncate = false)
{
    HANDLE h = CreateFileW(path, GENERIC_WRITE,
                           FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                           NULL, truncate ? CREATE_ALWAYS : OPEN_ALWAYS,
                           FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) return NULL;
    int fd = _open_osfhandle((intptr_t)h, _O_APPEND);
    if (fd < 0) { CloseHandle(h); return NULL; }
    // 必须显式把 fd 设成 _O_U8TEXT：`ccs=UTF-8` 只有 _wfsopen/_wsopen 认，
    // 换成 CreateFileW + _fdopen 之后它被**静默忽略**，宽字符就按 "C" locale 转换，
    // 结果是每行从第一个中文字符处被截断（2026-10-19 实测：主日志 20 万行里含中文的行 = 0，
    // [VIEW]/[BAG]/[ENUM] 全只剩标签 —— 等于把这几轮的探针全废了）。
    _setmode(fd, _O_U8TEXT);
    FILE *f = _fdopen(fd, truncate ? "w" : "a");
    if (!f) { _close(fd); return NULL; }
    if (!truncate) fseek(f, 0, SEEK_END);
    return f;
}

inline void ProbeLogRelease()
{
    FILE **slot = ProbeLogFileSlot();
    EnterCriticalSection(&ProbeLogCs());
    if (*slot) { fclose(*slot); *slot = NULL; }
    LeaveCriticalSection(&ProbeLogCs());
}

// ── 缓存/日志「解除占用」（2026-10-17）────────────────────────────────────
// 设置里点「删除全部缓存」时，真正攥着 erf-cache.db 和日志文件的是**加载了本 DLL 的
// explorer 进程**：这里一个长期 sqlite 连接 + 一个长期 FILE*。只删文件必然报"被占用"，
// 退出常驻服务也没用（那就是 explorer）。改法：客户端把注册表 CacheEpoch 加一，
// 本进程在正常活动点上（写日志 / 枚举）看到 epoch 变了，就主动关掉这两个句柄，
// 文件立刻可删。sqlite 的关闭由 FtpMeta.h 注册的钩子负责（这里不认识 sqlite）。
typedef void (*ErfCacheReleaseFn)();
inline ErfCacheReleaseFn &ErfCacheReleaseHook() { static ErfCacheReleaseFn v = NULL; return v; }

inline void ErfCacheEpochTick()
{
    static LONG s_seen = 0x7FFFFFFF;      // 0x7FFFFFFF = 还没读过
    static ULONGLONG s_lastCheck = 0;
    ULONGLONG now = GetTickCount64();
    if (s_seen != 0x7FFFFFFF && now - s_lastCheck < 2000) return;
    s_lastCheck = now;
    DWORD v = 0;
    DWORD cb = sizeof(v);
    if (ERROR_SUCCESS != RegGetValueW(HKEY_CURRENT_USER, L"Software\\ExplorerRemoteFs",
                                      L"CacheEpoch", RRF_RT_REG_DWORD, NULL, &v, &cb))
    {
        if (s_seen == 0x7FFFFFFF) s_seen = 0;
        return;
    }
    if (s_seen == 0x7FFFFFFF) { s_seen = (LONG)v; return; }
    if (s_seen == (LONG)v) return;
    s_seen = (LONG)v;
    if (ErfCacheReleaseHook()) ErfCacheReleaseHook();      // 关 sqlite + 清内存列表
    ProbeLogRelease();                                      // 关日志句柄（下一次写自动重开）
}

inline void ProbeLog(const wchar_t *fmt, ...){
    // 句柄**保留**（性能）+ 以 FILE_SHARE_DELETE 打开（随时可被外部删除）
    // + 每 2 秒查一次路径，被删掉就重开。三条各挡一个实测过的坑：
    //   * 每行 open/close：一次枚举上千行 → 上千次文件开合，ERF 窗口初开明显卡
    //     （2026-10-17 就这么写过，同一根因在 2026-09-02 也翻过车：IO 风暴冻住 explorer）。
    //   * 长期句柄但不带 FILE_SHARE_DELETE：外部既删不掉也改不了名（实测 rename 也被拒），
    //     那就是"退出 ERF 服务程序还是删不掉缓存"的成因。
    //   * 只带 share-delete 而不查路径：外部删除后本进程继续往孤儿文件里写，日志静默消失。
    // 于是"占用"这个状态不存在（随时删得掉），又不必为每行付出开合的代价。
    static ULONGLONG s_lastAliveCheck = 0;
    CRITICAL_SECTION &s_lock = ProbeLogCs();
    FILE *&s_f = *ProbeLogFileSlot();
    const wchar_t *path = ProbeLogPath();
    if (!path[0]) return;
    EnterCriticalSection(&s_lock);
    ULONGLONG now = GetTickCount64();
    if (s_f && now - s_lastAliveCheck > 2000)
    {
        s_lastAliveCheck = now;
        if (INVALID_FILE_ATTRIBUTES == GetFileAttributesW(path))
        {
            fclose(s_f);       // 已被外部删走/移走：丢掉孤儿句柄，下面重开新文件
            s_f = NULL;
        }
    }
    if (!s_f) s_f = OpenSharedLogFile(path);
    if (s_f && _ftelli64(s_f) > 40LL * 1024 * 1024)
    {
        // 4MB 就从头覆盖会抹掉"多用几天再回看"的现场；抬到 40MB，取证走按天的 erf-probe。
        fclose(s_f);
        s_f = OpenSharedLogFile(path, true);
    }
    if (s_f)
    {
        fwprintf(s_f, L"[%llu] ", now);
        va_list args;
        va_start(args, fmt);
        vfwprintf(s_f, fmt, args);
        va_end(args);
        fwprintf(s_f, L"\n");
        fflush(s_f);
    }
    LeaveCriticalSection(&s_lock);
}

// ── 取证日志（2026-10-17 新增，与主日志分开）───────────────────────────────
// %LOCALAPPDATA%\ExplorerRemoteFs\logs\erf-probe-YYYYMMDD.log
//
// 为什么要单独一份：
//   1) 主日志超过 4MB 就从头覆盖。用户"多用几天再回看"的那次现场，会被后面正常的
//      浏览冲掉 —— 取证日志必须按天分文件、不截断，才能事后对得上。
//   2) 主日志里 [SAMPLE]/[NAME]/[ATTR] 是高频噪声，找一行 [VIEW] 要翻几万行。
// 约定：这里只放**低频、每条都有诊断价值**的行（一次导航 / 一次改动 / 一次回写）。
// 因此可以每次写入 open→write→close：文件随时能被设置里的「删除日志」删掉，
// 不会像主日志那样被长期句柄占住（那正是"缓存文件被锁、删不掉"的同一种难受）。
inline const wchar_t *ErfProbeLogPath()
{
    static wchar_t s_path[MAX_PATH] = {};
    if (s_path[0]) return s_path;

    wchar_t dir[MAX_PATH] = {};
    if (FAILED(SHGetFolderPathW(NULL, CSIDL_LOCAL_APPDATA, NULL, 0, dir)))
    {
        DWORD n = GetTempPathW(MAX_PATH, dir);
        if (n == 0 || n >= MAX_PATH - 64) return s_path;
    }
    StringCchCatW(dir, MAX_PATH, L"\\ExplorerRemoteFs\\logs");
    CreateDirectoryW(dir, NULL);
    SYSTEMTIME st = {};
    GetLocalTime(&st);
    WCHAR name[64];
    StringCchPrintfW(name, ARRAYSIZE(name), L"\\erf-probe-%04d%02d%02d.log", st.wYear, st.wMonth, st.wDay);
    StringCchCatW(dir, MAX_PATH, name);
    StringCchCopyW(s_path, MAX_PATH, dir);
    return s_path;
}

inline void ErfProbeLog(const wchar_t *fmt, ...)
{
    // 与主日志同一套写法：**句柄保留**，但带 FILE_SHARE_DELETE 所以随时能被删；
    // 每 2 秒查一次路径，被删掉就重开。之前这里是"每行 open/close"，而 [BAG]/[ENUM]
    // 这类行落在 BindToObject / EnumObjects 上（导航树也要走），一次打开目录就是几十次
    // 文件创建 → 用户实测"首屏转 3 秒、滚动卡、连左侧导航树都要等 2 秒"。
    static FILE *s_slot = NULL;
    static ULONGLONG s_lastAliveCheck = 0;
    const wchar_t *path = ErfProbeLogPath();
    if (!path[0]) return;
    CRITICAL_SECTION &cs = ProbeLogCs();
    EnterCriticalSection(&cs);
    ULONGLONG now = GetTickCount64();
    if (s_slot && now - s_lastAliveCheck > 2000)
    {
        s_lastAliveCheck = now;
        if (INVALID_FILE_ATTRIBUTES == GetFileAttributesW(path)) { fclose(s_slot); s_slot = NULL; }
    }
    if (!s_slot) s_slot = OpenSharedLogFile(path);
    if (s_slot)
    {
        if (_ftelli64(s_slot) > 40LL * 1024 * 1024) { fclose(s_slot); s_slot = OpenSharedLogFile(path, true); }
        if (s_slot)
        {
            if (_ftelli64(s_slot) == 0)
                fwprintf(s_slot, L"# ERF 取证日志  build=%hs %hs  pid=%lu\n",
                         __DATE__, __TIME__, GetCurrentProcessId());
            SYSTEMTIME st = {};
            GetLocalTime(&st);
            fwprintf(s_slot, L"[%02d:%02d:%02d.%03d] ", st.wHour, st.wMinute, st.wSecond, st.wMilliseconds);
            va_list args;
            va_start(args, fmt);
            vfwprintf(s_slot, fmt, args);
            va_end(args);
            fwprintf(s_slot, L"\n");
            fflush(s_slot);
        }
    }
    LeaveCriticalSection(&cs);
}
