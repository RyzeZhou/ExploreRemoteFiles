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

inline void ProbeLog(const wchar_t *fmt, ...){
    static FILE *s_f = NULL;
    static CRITICAL_SECTION s_lock = {};
    static bool s_init = false;
    if (!s_init)
    {
        InitializeCriticalSection(&s_lock);
        s_init = true;
    }
    EnterCriticalSection(&s_lock);
    if (!s_f)
    {
        // _SH_DENYNO: keep the log readable by other processes (diagnostics).
        //
        // ccs=UTF-8 不能省：文本模式下 fwprintf 按 CRT 的当前 locale（默认 "C"）把宽字符
        // 转成本地代码页，**只要行里出现非 ASCII 字符，那一行就从那里被截断**。
        // 实测（2026-09-18）：24802 行日志里含中文的行数 = 0，
        // `[DIAG] PropSheet: hwnd=… parent=…`（ContextMenu.cpp 的取证行）只剩 "[DIAG] PropSheet: "
        // —— 中文写在参数后面，两个 HWND 全丢了，害得 Win11 上的问题没法定位。
        const wchar_t *path = ProbeLogPath();
        if (path[0]) s_f = _wfsopen(path, L"a, ccs=UTF-8", _SH_DENYNO);
    }
    if (s_f)
    {
        // Rotate: if the log has grown past ~4 MB, truncate it and start over.
        if (_ftelli64(s_f) > 4LL * 1024 * 1024)
        {
            fclose(s_f);
            const wchar_t *path = ProbeLogPath();
            s_f = path[0] ? _wfsopen(path, L"w, ccs=UTF-8", _SH_DENYNO) : NULL;
        }
        if (s_f)
        {
            // ms timestamp prefix so navigation "busy windows" can be measured.
            fwprintf(s_f, L"[%llu] ", GetTickCount64());
            va_list args;
            va_start(args, fmt);
            vfwprintf(s_f, fmt, args);
            va_end(args);
            fwprintf(s_f, L"\n");
            fflush(s_f);
        }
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
    const wchar_t *path = ErfProbeLogPath();
    if (!path[0]) return;

    FILE *f = _wfsopen(path, L"a, ccs=UTF-8", _SH_DENYNO);
    if (!f) return;

    SYSTEMTIME st = {};
    GetLocalTime(&st);
    BOOL fresh = (_ftelli64(f) == 0);
    if (fresh)
    {
        // 文件头写清是哪一次构建产出的：将来"用户跑的到底是哪版"不用再靠哈希对。
        fwprintf(f, L"# ERF 取证日志  build=%hs %hs  pid=%lu\n",
                 __DATE__, __TIME__, GetCurrentProcessId());
    }
    fwprintf(f, L"[%02d:%02d:%02d.%03d] ", st.wHour, st.wMinute, st.wSecond, st.wMilliseconds);
    va_list args;
    va_start(args, fmt);
    vfwprintf(f, fmt, args);
    va_end(args);
    fwprintf(f, L"\n");
    fclose(f);
}
