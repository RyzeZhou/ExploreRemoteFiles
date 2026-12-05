#pragma once
// Shared PIDL-external FTP metadata cache for the Microsoft-core namespace.
// Keyed by directory path; short TTL; cleared after successful mutations.
// Explorer process performs no network I/O (spawns the CLI bridge), but we
// avoid spawning a new process for every Properties dialog / Details cell.
#include <windows.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <strsafe.h>
#include <wchar.h>
#include <wctype.h>
#include <string>
#include <time.h>
#include <vector>
#include <algorithm>
#include <unordered_map>
#include <unordered_set>
#include "ProbeLog.h"
#include "Utils.h"   // ErfHostIsExplorer：MRU 后台活只在资源管理器宿主里跑
#include "FtpSites.h"   // FtpSiteFind：两段式要认站点类型（wsl 才跑第二段）
inline BOOL FtpSiteIsWsl(PCWSTR site);   // 前向声明：磁盘缓存闸门在定义之前用到

// ---------------------------------------------------------------------------
// 「传输票据」(.erfdl) 开关：打开后 Ctrl+C 产出的"虚拟文件"是**票据**（几百字节），
// 不再是文件载荷。双击票据（由服务解析）才会真正下载到**票据所在目录**。
// HKCU\Software\ExplorerRemoteFs\UseTransferTicket（DWORD，缺省 0）。
// ---------------------------------------------------------------------------
inline BOOL ErfUseTransferTicket()
{
    // 每次现读（设置页勾选/取消要立刻生效，不能等重启资源管理器）。
    DWORD v = 0, cb = sizeof(v), type = 0;
    HKEY k = NULL;
    if (ERROR_SUCCESS != RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\ExplorerRemoteFs", 0, KEY_READ, &k)) return FALSE;
    BOOL on = (ERROR_SUCCESS == RegQueryValueExW(k, L"UseTransferTicket", NULL, &type, (LPBYTE)&v, &cb) &&
               type == REG_DWORD && v != 0);
    RegCloseKey(k);
    return on;
}

// ── 票据（MKTICKET）桥接 ────────────────────────────────────────────────────
// 服务登记"这次要传什么"并回 jobId；票据文本（只有 magic/version/jobId）由调用方拼，
// 服务**不把路径写进票据**（防泄露/防篡改）。
struct FtpTicketItem
{
    std::wstring remote;   // 远程全路径
    std::wstring name;     // 名字（含扩展名）
    ULONGLONG size;
    DWORD mtime;
    BOOL isFolder;
};

// （FtpBridgeMakeTicket 实现在下面、依赖管道小工具，见 FtpBridgeFetchDir 之后。）

// ---------------------------------------------------------------------------
// Shell 资源协议实验档位（2026-09-20）：HKCU\Software\ExplorerRemoteFs\ShellResourceMode
// IShellItemResources 是**未公开协议**（SDK 无文档/样例）。Shell 的复制引擎经
// ITransferSource::OpenItem 拿到资源对象后，可能：只要元数据、或者要枚举资源、
// 或者干脆不要资源而直接要 IStream。不同版本/不同来源行为不同，所以做成档位：
//   0（默认）= 返回资源对象，EnumResources 枚举 1 个"数据资源"（自定义 GUID）
//   1        = 同上，但资源 GUID 用 GUID_NULL（"默认数据流"的常见约定）
//   2        = OpenItem(IShellItemResources) 直接返回 S_FALSE + NULL（表示没有资源）
//   3        = OpenItem(IShellItemResources) 直接返回 E_NOTIMPL
// 改完重启 explorer 生效，不需要重装。
// ---------------------------------------------------------------------------
inline DWORD ErfShellResourceMode()
{
    static volatile LONG s_loaded = 0;
    static DWORD s_value = 0;
    if (InterlockedCompareExchange(&s_loaded, 1, 0) == 0)
    {
        HKEY k = NULL;
        if (ERROR_SUCCESS == RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\ExplorerRemoteFs", 0, KEY_READ, &k))
        {
            DWORD v = 0, cb = sizeof(v), type = 0;
            if (ERROR_SUCCESS == RegQueryValueExW(k, L"ShellResourceMode", NULL, &type, (LPBYTE)&v, &cb) &&
                type == REG_DWORD)
                s_value = v;
            RegCloseKey(k);
        }
    }
    return s_value;
}

// ---------------------------------------------------------------------------
// 复制/粘贴的数据通路：
//   1（默认）= 提供 CFSTR_FILEDESCRIPTORW / CFSTR_FILECONTENTS。**实测结论（2026-09-20）**：
//              Explorer 复制虚拟文件夹时只能走这条通路 —— ITransferSource 在 Win11 上
//              只被用于删除/移动/元数据；复制引擎拿到 IShellItemResources 后就收工，
//              从不要 IStream（四种资源档位都试过）。关掉 FD 的结果就是"只有占位、没有数据"。
//              原来的"占 UI 线程"问题改由 CRemoteStream **边下边读**解决。
//   0 = 不提供虚拟文件格式（实验档，仅供对照）。
// 读 HKCU\Software\ExplorerRemoteFs\UseVirtualFileFormats（DWORD，缺省=1）。
// ---------------------------------------------------------------------------
inline BOOL ErfUseVirtualFileFormats()
{
    static volatile LONG s_loaded = 0;
    static BOOL s_value = TRUE;   // 默认走 FD/FILECONTENTS（唯一能真正拿到数据的通路）
    if (InterlockedCompareExchange(&s_loaded, 1, 0) == 0)
    {
        HKEY k = NULL;
        if (ERROR_SUCCESS == RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\ExplorerRemoteFs", 0, KEY_READ, &k))
        {
            DWORD v = 0, cb = sizeof(v), type = 0;
            if (ERROR_SUCCESS == RegQueryValueExW(k, L"UseVirtualFileFormats", NULL, &type, (LPBYTE)&v, &cb) &&
                type == REG_DWORD)
                s_value = (v != 0);
            RegCloseKey(k);
        }
    }
    return s_value;
}
// Module lifetime: worker threads below must pin the DLL (DllCanUnloadNow
// only counts COM objects; an unpinned background thread that outlives the
// last object crashed hosts AFTER unload: svchost _unloaded 0xc0000005,
// 2026-09-20). Same declarations as Utils.h; repeated here to avoid a cycle.
void DllAddRef();
void DllRelease();

// Display language for strings created directly by the Explorer extension.
// zh-CN and en-US are built into the binary. Other language codes are read
// from %APPDATA%\ExplorerRemoteFs\explorer-translations.yaml.
struct ExplorerTranslation { std::wstring key; std::wstring value; };
inline void ExplorerTrim(std::wstring &text)
{
    size_t first = text.find_first_not_of(L" \t\r");
    size_t last = text.find_last_not_of(L" \t\r");
    text = first == std::wstring::npos ? L"" : text.substr(first, last - first + 1);
}
inline void ExplorerUnescapeYaml(std::wstring &text)
{
    std::wstring result;
    result.reserve(text.size());
    for (size_t i = 0; i < text.size(); ++i)
    {
        if (text[i] == L'\\' && i + 1 < text.size())
        {
            WCHAR escaped = text[++i];
            if (escaped == L'n') { result += L'\n'; continue; }
            if (escaped == L'r') { result += L'\r'; continue; }
            if (escaped == L't') { result += L'\t'; continue; }
            result += escaped;
            continue;
        }
        result += text[i];
    }
    text.swap(result);
}inline void ExplorerGetLanguage(PWSTR value, UINT cch)
{
    if (!value || cch == 0) return;
    StringCchCopyW(value, cch, L"zh-CN");
    DWORD cb = cch * sizeof(WCHAR);
    RegGetValueW(HKEY_CURRENT_USER, L"Software\\ExplorerRemoteFs", L"ExplorerLanguage",
                 RRF_RT_REG_SZ, NULL, value, &cb);
}
inline BOOL ExplorerReadTranslations(PCWSTR language, std::vector<ExplorerTranslation> &out)
{
    out.clear();
    WCHAR appData[MAX_PATH] = {};
    DWORD n = GetEnvironmentVariableW(L"APPDATA", appData, ARRAYSIZE(appData));
    if (!n || n >= ARRAYSIZE(appData)) return FALSE;
    WCHAR path[MAX_PATH] = {};
    if (FAILED(StringCchPrintfW(path, ARRAYSIZE(path), L"%s\\ExplorerRemoteFs\\explorer-translations.yaml", appData))) return FALSE;
    HANDLE file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (file == INVALID_HANDLE_VALUE) return FALSE;
    DWORD size = GetFileSize(file, NULL);
    if (size == INVALID_FILE_SIZE || size > 512 * 1024) { CloseHandle(file); return FALSE; }
    std::string bytes(size, '\0'); DWORD read = 0;
    BOOL ok = size == 0 || ReadFile(file, &bytes[0], size, &read, NULL);
    CloseHandle(file);
    if (!ok || read != size) return FALSE;
    int cch = MultiByteToWideChar(CP_UTF8, 0, bytes.data(), (int)bytes.size(), NULL, 0);
    if (cch <= 0) return FALSE;
    std::wstring yaml((size_t)cch, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, bytes.data(), (int)bytes.size(), &yaml[0], cch);
    std::wstring active;
    size_t pos = 0;
    while (pos <= yaml.size())
    {
        size_t eol = yaml.find(L'\n', pos); if (eol == std::wstring::npos) eol = yaml.size();
        std::wstring line = yaml.substr(pos, eol - pos); pos = eol + 1;
        if (line.empty() || line[0] == L'#') continue;
        BOOL indented = line[0] == L' ' || line[0] == L'\t';
        ExplorerTrim(line); if (line.empty() || line[0] == L'#') continue;
        size_t colon = line.find(L':'); if (colon == std::wstring::npos) continue;
        if (!indented)
        {
            active = line.substr(0, colon); ExplorerTrim(active);
            continue;
        }
        if (0 != lstrcmpiW(active.c_str(), language)) continue;
        std::wstring key = line.substr(0, colon), value = line.substr(colon + 1);
        ExplorerTrim(key); ExplorerTrim(value);
        if (value.size() >= 2 && ((value.front() == L'"' && value.back() == L'"') || (value.front() == L'\'' && value.back() == L'\'')))
            value = value.substr(1, value.size() - 2);
        ExplorerUnescapeYaml(value);
        if (!key.empty() && !value.empty()) out.push_back({ key, value });
    }
    return !out.empty();
}
inline PCWSTR ExplorerText(PCWSTR key, PCWSTR zh, PCWSTR en)
{
    WCHAR language[32] = {}; ExplorerGetLanguage(language, ARRAYSIZE(language));
    if (0 == lstrcmpiW(language, L"zh-CN")) return zh;
    if (0 == lstrcmpiW(language, L"en-US")) return en;
    static std::wstring loadedLanguage;
    static std::vector<ExplorerTranslation> translations;
    if (0 != lstrcmpiW(loadedLanguage.c_str(), language))
    {
        loadedLanguage = language;
        ExplorerReadTranslations(language, translations);
    }
    for (auto const &item : translations)
        if (0 == lstrcmpW(item.key.c_str(), key)) return item.value.c_str();
    return en;
}
inline PCWSTR ExplorerUiText(PCWSTR zh, PCWSTR en) { return ExplorerText(L"", zh, en); }
// CLI bridge path: HKCU\Software\ExplorerRemoteFs\CliPath (set by install.ps1).
// If the registry value is missing or stale, resolve the CLI next to this DLL
// so the installed package remains relocatable. The old development path is
// the development checkout is derived from the DLL location as a compatibility fallback.
inline const WCHAR *GetCliPath()
{
    static WCHAR s_path[MAX_PATH] = {};
    if (!s_path[0])
    {
        DWORD cb = sizeof(s_path);
        LONG r = RegGetValueW(HKEY_CURRENT_USER, L"Software\\ExplorerRemoteFs", L"CliPath",
                              RRF_RT_REG_SZ, NULL, s_path, &cb);
        if (r == ERROR_SUCCESS && s_path[0] &&
            GetFileAttributesW(s_path) != INVALID_FILE_ATTRIBUTES)
            return s_path;

        s_path[0] = L'\0';

        HMODULE module = NULL;
        if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                                   GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                               reinterpret_cast<LPCWSTR>(&GetCliPath), &module))
        {
            WCHAR modulePath[MAX_PATH] = {};
            DWORD length = GetModuleFileNameW(module, modulePath, ARRAYSIZE(modulePath));
            if (length > 0 && length < ARRAYSIZE(modulePath))
            {
                WCHAR *slash = wcsrchr(modulePath, L'\\');
                if (slash)
                {
                    *slash = L'\0';
                    StringCchPrintfW(s_path, ARRAYSIZE(s_path),
                                     L"%s\\cli\\ExplorerRemoteFs.Cli.exe", modulePath);
                    if (GetFileAttributesW(s_path) != INVALID_FILE_ATTRIBUTES)
                        return s_path;
                    s_path[0] = L'\0';

                    StringCchPrintfW(s_path, ARRAYSIZE(s_path),
                                     L"%s\\..\\..\\dist\\cli\\ExplorerRemoteFs.Cli.exe", modulePath);
                    if (GetFileAttributesW(s_path) != INVALID_FILE_ATTRIBUTES)
                        return s_path;
                    s_path[0] = L'\0';
                }
            }
        }
    }
    return s_path;
}

// GUI client path: written by install.ps1. It activates the resident tray
// manager from Explorer without relying on a development checkout path.
inline const WCHAR *GetClientPath()
{
    static WCHAR s_path[MAX_PATH] = {};
    if (!s_path[0])
    {
        DWORD cb = sizeof(s_path);
        LONG r = RegGetValueW(HKEY_CURRENT_USER, L"Software\\ExplorerRemoteFs", L"ClientPath",
                              RRF_RT_REG_SZ, NULL, s_path, &cb);
        if (r == ERROR_SUCCESS && s_path[0] && GetFileAttributesW(s_path) != INVALID_FILE_ATTRIBUTES)
            return s_path;
        s_path[0] = L'\0';
        HMODULE module = NULL;
        if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                                   GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                               reinterpret_cast<LPCWSTR>(&GetClientPath), &module))
        {
            WCHAR modulePath[MAX_PATH] = {};
            DWORD length = GetModuleFileNameW(module, modulePath, ARRAYSIZE(modulePath));
            if (length > 0 && length < ARRAYSIZE(modulePath))
            {
                WCHAR *slash = wcsrchr(modulePath, L'\\');
                if (slash)
                {
                    *slash = L'\0';
                    StringCchPrintfW(s_path, ARRAYSIZE(s_path), L"%s\\client\\RemoteFsClient.exe", modulePath);
                    if (GetFileAttributesW(s_path) != INVALID_FILE_ATTRIBUTES) return s_path;
                    s_path[0] = L'\0';
                }
            }
        }
    }
    return s_path;
}
// The resident tray process owns the long-lived provider connection pool.
// Use it for listings when available; callers fall back to the one-shot CLI
// when the control center is intentionally not running.
inline BOOL FtpBridgeWriteLine(HANDLE pipe, PCWSTR value)
{
    PCWSTR source = value ? value : L"";
    int cch = lstrlenW(source); // Exclude the terminator: the wire format is UTF-8 text plus '\n'.
    std::string line;
    if (cch > 0)
    {
        int cb = WideCharToMultiByte(CP_UTF8, 0, source, cch, NULL, 0, NULL, NULL);
        if (cb <= 0) return FALSE;
        line.resize((size_t)cb);
        if (!WideCharToMultiByte(CP_UTF8, 0, source, cch, &line[0], cb, NULL, NULL)) return FALSE;
    }
    line += '\n';
    DWORD written = 0;
    return WriteFile(pipe, line.data(), (DWORD)line.size(), &written, NULL) && written == line.size();
}

// 一次"问路径"的桥接请求：LIST = 列整个目录，STAT = 只问这一个路径自己（不碰父目录的列表）。
// 两者响应形状完全一致（13 列 ITEM 行 + BRIDGE-END），所以读方也共用。
inline BOOL FtpBridgeQuery(PCWSTR operation, PCWSTR site, PCWSTR path, std::string &text, ULONGLONG timeoutMs)
{
    text.clear();
    const WCHAR pipeName[] = L"\\\\.\\pipe\\ExplorerRemoteFs.Bridge.v1";
    const ULONGLONG started = GetTickCount64();
    HANDLE pipe = INVALID_HANDLE_VALUE;
    DWORD lastError = ERROR_SUCCESS;

    // A first folder open causes Explorer to ask more than once (binding/view
    // preparation). Do not turn a briefly busy resident bridge into a separate
    // one-shot CLI session; wait for a queued pipe instance instead.
    for (int attempt = 0; attempt < 3; ++attempt)
    {
        pipe = CreateFileW(pipeName, GENERIC_READ | GENERIC_WRITE, 0, NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
        if (pipe != INVALID_HANDLE_VALUE) break;
        lastError = GetLastError();
        if (lastError != ERROR_PIPE_BUSY || !WaitNamedPipeW(pipeName, 5000)) break;
    }
    if (pipe == INVALID_HANDLE_VALUE)
    {
        ProbeLog(L"[BRIDGE] unavailable op=%s site='%s' path='%s' err=%lu elapsed=%llu", operation, site, path ? path : L"/", lastError, GetTickCount64() - started);
        return FALSE;
    }

    BOOL sent = FtpBridgeWriteLine(pipe, operation) && FtpBridgeWriteLine(pipe, site) &&
                FtpBridgeWriteLine(pipe, (path && path[0]) ? path : L"/");
    if (sent)
    {
        // Bounded read: a synchronous ReadFile here has NO timeout, so a stalled
        // server would hang the enumerating thread forever (Explorer freeze seen
        // after mutations). Poll with PeekNamedPipe and give up after timeoutMs
        // (8s default; the wsl sync-enum path passes a tighter bound); the
        // caller then falls back to the CLI path, which has its own timeout.
        char buf[4096]; DWORD got = 0;
        const ULONGLONG deadline = GetTickCount64() + timeoutMs;
        while (GetTickCount64() < deadline)
        {
            DWORD avail = 0;
            if (!PeekNamedPipe(pipe, NULL, 0, NULL, &avail, NULL)) break;   // server closed
            if (avail > 0)
            {
                if (!ReadFile(pipe, buf, sizeof(buf), &got, NULL) || got == 0) break;
                text.append(buf, got);
                // 终止符只可能在流尾（≤12 字节）：全串 find 是 O(n²)，10 万文件的 ~15MB
                // 响应会被数千次追加 × 每次全串扫描拖成几十 GB 的纯扫描。只看尾巴 32 字节
                //（终止符 + 断块边界余量），跨块也必在窗口内。
                {
                    size_t from = text.size() > 32 ? text.size() - 32 : 0;
                    if (text.find("BRIDGE-END", from) != std::string::npos ||
                        text.rfind("FAIL:", 0) == 0) break;
                }
            }
            else Sleep(25);
        }
        ProbeLog(L"[BRIDGE] read done sent=%d bytes=%u (deadline)", sent, (UINT)text.size());
    }
    CloseHandle(pipe);
    BOOL complete = text.find("BRIDGE-END\r\n") != std::string::npos ||
                    text.find("BRIDGE-END\n") != std::string::npos || text.rfind("FAIL:", 0) == 0;
    ProbeLog(L"[BRIDGE] op=%s site='%s' path='%s' sent=%d complete=%d bytes=%u elapsed=%llu",
             operation, site, path ? path : L"/", sent, complete, (UINT)text.size(), GetTickCount64() - started);
    return sent && complete;
}

inline BOOL FtpBridgeList(PCWSTR site, PCWSTR path, std::string &text, ULONGLONG timeoutMs = 8000)
{
    return FtpBridgeQuery(L"LIST", site, path, text, timeoutMs);
}

// 只问一个路径自己。祖先"可穿越不可列"时（/mnt/sdb1 这类 711）靠它把地址栏的深层路径绑上。
// 时间预算给得比 LIST 短：它答不上来就意味着这条路走不通，别把 shell 的解析线程拖住。
inline BOOL FtpBridgeStat(PCWSTR site, PCWSTR path, std::string &text, ULONGLONG timeoutMs = 1200)
{
    return FtpBridgeQuery(L"STAT", site, path, text, timeoutMs);
}

// 问"这个符号链接到底指向什么"：OK folder / OK file / OK dangling / OK unresolved。
// 预算是正常超时（20s）而不是列目录那 600ms —— 这是用户点了"继续解析"之后在等答案。
// 服务侧用独立连接处理，不会挡住同一站点的其它浏览请求。
inline BOOL FtpBridgeResolve(PCWSTR site, PCWSTR path, std::string &text, ULONGLONG timeoutMs = 20000)
{
    return FtpBridgeQuery(L"RESOLVE", site, path, text, timeoutMs);
}

// Synchronous mutation request to the resident service.  This is used from
// ITransferSource, where Explorer's IFileOperation must not receive success
// until the remote deletion is actually complete.  The service owns the
// provider/session and its task queue; this DLL only waits for its final OK or
// FAIL line while Explorer displays the native progress UI.
inline BOOL FtpBridgeDelete(PCWSTR site, PCWSTR path, BOOL recursive, std::string &response)
{
    response.clear();
    const WCHAR pipeName[] = L"\\\\.\\pipe\\ExplorerRemoteFs.Bridge.v1";
    HANDLE pipe = INVALID_HANDLE_VALUE;
    DWORD lastError = ERROR_SUCCESS;
    for (int attempt = 0; attempt < 3; ++attempt)
    {
        pipe = CreateFileW(pipeName, GENERIC_READ | GENERIC_WRITE, 0, NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
        if (pipe != INVALID_HANDLE_VALUE) break;
        lastError = GetLastError();
        if (lastError != ERROR_PIPE_BUSY || !WaitNamedPipeW(pipeName, 5000)) break;
    }
    if (pipe == INVALID_HANDLE_VALUE)
    {
        ProbeLog(L"[XFER] resident delete bridge unavailable site='%s' path='%s' err=%lu", site ? site : L"", path ? path : L"", lastError);
        return FALSE;
    }

    BOOL sent = FtpBridgeWriteLine(pipe, L"DELETE") &&
                FtpBridgeWriteLine(pipe, site ? site : L"") &&
                FtpBridgeWriteLine(pipe, path ? path : L"/") &&
                FtpBridgeWriteLine(pipe, recursive ? L"1" : L"0");
    const ULONGLONG deadline = GetTickCount64() + 15ull * 60ull * 1000ull;
    if (sent)
    {
        while (GetTickCount64() < deadline)
        {
            DWORD avail = 0;
            if (!PeekNamedPipe(pipe, NULL, 0, NULL, &avail, NULL)) break;
            if (avail > 0)
            {
                char buf[1024]; DWORD got = 0;
                if (!ReadFile(pipe, buf, sizeof(buf), &got, NULL) || got == 0) break;
                response.append(buf, got);
                if (response.find('\n') != std::string::npos) break;
            }
            else Sleep(25);
        }
    }
    CloseHandle(pipe);
    BOOL ok = sent && response.rfind("OK", 0) == 0;
    ProbeLog(L"[XFER] resident delete bridge site='%s' path='%s' recursive=%d sent=%d ok=%d reply='%hs'",
             site ? site : L"", path ? path : L"", recursive, sent, ok, response.c_str());
    return ok;
}

// ── 桥接管道的小工具（发起/查询共用）──────────────────────────────────────
inline HANDLE FtpBridgeOpenPipe()
{
    const WCHAR pipeName[] = L"\\\\.\\pipe\\ExplorerRemoteFs.Bridge.v1";
    for (int attempt = 0; attempt < 3; ++attempt)
    {
        HANDLE pipe = CreateFileW(pipeName, GENERIC_READ | GENERIC_WRITE, 0, NULL, OPEN_EXISTING,
                                  FILE_ATTRIBUTE_NORMAL, NULL);
        if (pipe != INVALID_HANDLE_VALUE) return pipe;
        if (GetLastError() != ERROR_PIPE_BUSY || !WaitNamedPipeW(pipeName, 5000)) break;
    }
    return INVALID_HANDLE_VALUE;
}

inline BOOL FtpBridgeReadReply(HANDLE pipe, std::string &line, ULONGLONG timeoutMs)
{
    line.clear();
    const ULONGLONG deadline = GetTickCount64() + timeoutMs;
    while (GetTickCount64() < deadline)
    {
        DWORD avail = 0;
        if (!PeekNamedPipe(pipe, NULL, 0, NULL, &avail, NULL)) return FALSE;   // 服务关了连接
        if (avail > 0)
        {
            char buf[512]; DWORD got = 0;
            if (!ReadFile(pipe, buf, sizeof(buf), &got, NULL) || got == 0) return FALSE;
            line.append(buf, got);
            if (line.find('\n') != std::string::npos) return TRUE;
        }
        else
        {
            Sleep(20);
        }
    }
    return FALSE;
}

// wsl 混合站点（C1）的第二段元数据：LIST（\\wsl$，内容先出屏）渲染后，由后台线程
// 异步调用。请求三行：WSLSTAT / site / path；响应逐行 "POSIX\t..." 直到 "WSLSTAT-END"，
// 失败回一行 "FAIL: ..."。超时放宽到 15s —— 发行版冷启动时 wsl.exe 可能要等几秒。
inline BOOL FtpBridgeWslStat(PCWSTR site, PCWSTR path, std::string &text)
{
    text.clear();
    HANDLE pipe = FtpBridgeOpenPipe();
    if (pipe == INVALID_HANDLE_VALUE) return FALSE;
    BOOL sent = FtpBridgeWriteLine(pipe, L"WSLSTAT") &&
                FtpBridgeWriteLine(pipe, site ? site : L"") &&
                FtpBridgeWriteLine(pipe, (path && path[0]) ? path : L"/");
    if (sent)
    {
        char buf[4096]; DWORD got = 0;
        // 服务端 ListPosixMetadata 的 RunWsl 预算已放宽到 180s：10 万文件目录的
        // find+stat 本身就要几十秒，这里的读超时必须比它宽，否则服务还在算、
        // 扩展先放弃了（表现为 POSIX 永远不出来）。
        const ULONGLONG deadline = GetTickCount64() + 190000;
        while (GetTickCount64() < deadline)
        {
            DWORD avail = 0;
            if (!PeekNamedPipe(pipe, NULL, 0, NULL, &avail, NULL)) break;   // 服务关了连接
            if (avail > 0)
            {
                if (!ReadFile(pipe, buf, sizeof(buf), &got, NULL) || got == 0) break;
                text.append(buf, got);
                // 同 FtpBridgeList：只扫尾巴，终止符 ≤12 字节必在最后 32 字节窗口内
                {
                    size_t from = text.size() > 32 ? text.size() - 32 : 0;
                    if (text.find("WSLSTAT-END", from) != std::string::npos ||
                        text.rfind("FAIL:", 0) == 0) break;
                }
            }
            else Sleep(20);
        }
    }
    CloseHandle(pipe);
    BOOL complete = text.find("WSLSTAT-END\r\n") != std::string::npos ||
                    text.find("WSLSTAT-END\n") != std::string::npos;
    if (!sent || !complete)
        ProbeLog(L"[WSL] bridge stat incomplete site='%s' path='%s' bytes=%u",
                 site ? site : L"", path ? path : L"/", (UINT)text.size());
    return sent && complete;
}

// WSLDU：erf-agent（C2a）的 DU 统计，属性页「大小统计」页的数据源。
// 请求两行：WSLDU / site / path；成功回 "DU\t<files>\t<dirs>\t<du -sb字节>\t
// <大小>\t<占用空间>\t<实际占用>" + "DU-END"，失败回 "FAIL: ..."。
// 超时放宽到 120s —— 大树遍历（10 万文件 ext4 亚秒级，但留足余量）。
inline BOOL FtpBridgeWslDu(PCWSTR site, PCWSTR path, std::string &text)
{
    text.clear();
    HANDLE pipe = FtpBridgeOpenPipe();
    if (pipe == INVALID_HANDLE_VALUE) return FALSE;
    BOOL sent = FtpBridgeWriteLine(pipe, L"WSLDU") &&
                FtpBridgeWriteLine(pipe, site ? site : L"") &&
                FtpBridgeWriteLine(pipe, (path && path[0]) ? path : L"/");
    if (sent)
    {
        char buf[4096]; DWORD got = 0;
        const ULONGLONG deadline = GetTickCount64() + 120000;
        while (GetTickCount64() < deadline)
        {
            DWORD avail = 0;
            if (!PeekNamedPipe(pipe, NULL, 0, NULL, &avail, NULL)) break;
            if (avail > 0)
            {
                if (!ReadFile(pipe, buf, sizeof(buf), &got, NULL) || got == 0) break;
                text.append(buf, got);
                if (text.find("DU-END") != std::string::npos ||
                    text.rfind("FAIL:", 0) == 0) break;
            }
            else Sleep(20);
        }
    }
    CloseHandle(pipe);
    BOOL complete = text.find("DU-END\r\n") != std::string::npos ||
                    text.find("DU-END\n") != std::string::npos;
    if (!sent || !complete)
        ProbeLog(L"[WSL] bridge du incomplete site='%s' path='%s' bytes=%u",
                 site ? site : L"", path ? path : L"/", (UINT)text.size());
    return sent && complete;
}

// 发起一个后台下载：发请求 → 收 "STARTED <jobId>" → **立即返回**。
//
// 为什么不能像以前那样"发完就等回执直到文件下完"：命名管道的实例只有几个，
// 一个请求占着它几分钟，就等于把 LIST 一起堵死 —— 实测日志里已经出现过
// `[BRIDGE] unavailable site='WSL-SFTP' path='/home/zhou/AI_work' err=231 elapsed=5000`
//（err=231 就是 ERROR_PIPE_BUSY），用户那边看到的就是"复制时更卡了"。
inline BOOL FtpBridgeFetchStart(PCWSTR op, PCWSTR site, PCWSTR remote, PCWSTR local,
                                PCWSTR batchId, std::string &jobId)
{
    jobId.clear();
    HANDLE pipe = FtpBridgeOpenPipe();
    if (pipe == INVALID_HANDLE_VALUE)
    {
        ProbeLog(L"[XFER] fetch bridge unavailable op='%s' site='%s' err=%lu", op, site ? site : L"", GetLastError());
        return FALSE;
    }

    BOOL sent = FtpBridgeWriteLine(pipe, op) &&
                FtpBridgeWriteLine(pipe, site ? site : L"") &&
                FtpBridgeWriteLine(pipe, remote ? remote : L"") &&
                FtpBridgeWriteLine(pipe, local ? local : L"") &&
                FtpBridgeWriteLine(pipe, (batchId && batchId[0]) ? batchId : L"-");
    std::string line;
    BOOL got = sent && FtpBridgeReadReply(pipe, line, 15000);
    CloseHandle(pipe);

    if (!got || line.rfind("STARTED ", 0) != 0)
    {
        ProbeLog(L"[XFER] fetch start FAILED op='%s' reply='%hs'", op, line.c_str());
        return FALSE;
    }
    jobId = line.substr(8);
    while (!jobId.empty() && (jobId.back() == '\r' || jobId.back() == '\n')) jobId.pop_back();
    return !jobId.empty();
}

// 查询后台下载状态：RUNNING <done> <total> / DONE / FAILED <msg> / CANCELLED / UNKNOWN
inline BOOL FtpBridgeFetchStatus(PCWSTR jobId, std::string &line)
{
    line.clear();
    HANDLE pipe = FtpBridgeOpenPipe();
    if (pipe == INVALID_HANDLE_VALUE) return FALSE;
    BOOL sent = FtpBridgeWriteLine(pipe, L"FETCHSTATUS") && FtpBridgeWriteLine(pipe, jobId);
    BOOL got = sent && FtpBridgeReadReply(pipe, line, 15000);
    CloseHandle(pipe);
    return got;
}

// 通知常驻服务：这一批（batchId）别再跑了。
// 为什么需要它：Explorer 的复制对话框被取消时，我们这边只是"不再读流"，
// 服务侧照样会把文件（甚至整棵目录树）下完 —— 队列里任务还挂着、带宽白占，
// 用户看到的是"取消了却还在跑"。这条命令让取消**真的生效**。
inline BOOL FtpBridgeCancel(PCWSTR batchId, std::string &line)
{
    line.clear();
    if (!batchId || !batchId[0]) return FALSE;
    HANDLE pipe = FtpBridgeOpenPipe();
    if (pipe == INVALID_HANDLE_VALUE)
    {
        ProbeLog(L"[XFER] cancel: bridge unavailable batch='%s'", batchId);
        return FALSE;
    }
    BOOL sent = FtpBridgeWriteLine(pipe, L"CANCEL") && FtpBridgeWriteLine(pipe, batchId);
    BOOL got = sent && FtpBridgeReadReply(pipe, line, 5000);
    CloseHandle(pipe);
    BOOL confirmed = got && line.rfind("OK ", 0) == 0;
    ProbeLog(L"[XFER] cancel batch='%s' sent=%d confirmed=%d reply='%hs'",
             batchId, (int)sent, (int)confirmed, line.c_str());
    return confirmed;
}
// Explicit protocol outcome. Cancellation is not an error string: callers must
// not accidentally retry it as a transient download failure.
enum class FtpBridgeFetchState
{
    Failed,
    Done,
    Cancelled,
};

// 发起 + 等待完成。等待期间**不占管道**（每秒一次短查询），所以：
//   · 浏览请求不会被下载堵住；
//   · 用户在传输队列里点「取消」→ 服务侧中断下载 → 这里拿到明确 CANCELLED 终态。
inline FtpBridgeFetchState FtpBridgeFetchWait(PCWSTR op, PCWSTR site, PCWSTR remote, PCWSTR local,
                                              PCWSTR batchId, std::string &response)
{
    response.clear();
    std::string jobId;
    if (!FtpBridgeFetchStart(op, site, remote, local, batchId, jobId))
    {
        response = "FAIL: cannot start fetch";
        return FtpBridgeFetchState::Failed;
    }

    const ULONGLONG started = GetTickCount64();
    const ULONGLONG deadline = started + 120ull * 60ull * 1000ull;
    ProbeLog(L"[XFER] fetch started op='%s' remote='%s' batch='%s' job=%hs",
             op, remote ? remote : L"", batchId ? batchId : L"-", jobId.c_str());
    int tick = 0;
    for (;;)
    {
        Sleep(200);
        if (GetTickCount64() > deadline)
        {
            response = "FAIL: timeout";
            ProbeLog(L"[XFER] fetch terminal=failed reason=timeout job=%hs elapsed=%llu",
                     jobId.c_str(), GetTickCount64() - started);
            return FtpBridgeFetchState::Failed;
        }
        if (++tick % 5) continue;

        std::wstring wideJob(jobId.begin(), jobId.end());
        std::string st;
        if (!FtpBridgeFetchStatus(wideJob.c_str(), st)) continue;
        if (st.rfind("DONE", 0) == 0)
        {
            response = "OK";
            ProbeLog(L"[XFER] fetch terminal=done op='%s' remote='%s' job=%hs elapsed=%llu",
                     op, remote ? remote : L"", jobId.c_str(), GetTickCount64() - started);
            return FtpBridgeFetchState::Done;
        }
        if (st.rfind("CANCELLED", 0) == 0)
        {
            response = "CANCELLED";
            ProbeLog(L"[XFER] fetch terminal=cancelled job=%hs elapsed=%llu", jobId.c_str(), GetTickCount64() - started);
            return FtpBridgeFetchState::Cancelled;
        }
        if (st.rfind("FAILED", 0) == 0)
        {
            response = st;
            ProbeLog(L"[XFER] fetch terminal=failed job=%hs reply='%hs' elapsed=%llu",
                     jobId.c_str(), st.c_str(), GetTickCount64() - started);
            return FtpBridgeFetchState::Failed;
        }
        if (st.rfind("UNKNOWN", 0) == 0)
        {
            response = "FAIL: job lost";
            ProbeLog(L"[XFER] fetch terminal=failed reason=job-lost job=%hs elapsed=%llu",
                     jobId.c_str(), GetTickCount64() - started);
            return FtpBridgeFetchState::Failed;
        }
    }
}

inline FtpBridgeFetchState FtpBridgeFetch(PCWSTR site, PCWSTR remote, PCWSTR local, PCWSTR batchId, std::string &response)
{
    return FtpBridgeFetchWait(L"FETCH", site, remote, local, batchId, response);
}

inline FtpBridgeFetchState FtpBridgeFetchDir(PCWSTR site, PCWSTR remoteDir, PCWSTR localRoot, PCWSTR batchId, std::string &response)
{
    return FtpBridgeFetchWait(L"FETCHDIR", site, remoteDir, localRoot, batchId, response);
}

// ── 票据（MKTICKET）────────────────────────────────────────────────────────
// 服务登记"这次要传什么"并回 jobId；票据文本（只有 magic/version/jobId）由调用方拼，
// 服务**不把路径写进票据**（防泄露/防篡改）。放在这里是因为依赖上面的管道小工具。
inline BOOL FtpBridgeMakeTicket(PCWSTR site, const std::vector<FtpTicketItem> &items, std::string &jobId)
{
    jobId.clear();
    if (!site || !site[0] || items.empty()) return FALSE;
    HANDLE pipe = FtpBridgeOpenPipe();
    if (pipe == INVALID_HANDLE_VALUE)
    {
        ProbeLog(L"[TICKET] bridge unavailable site='%s'", site);
        return FALSE;
    }
    WCHAR count[32] = {};
    StringCchPrintfW(count, ARRAYSIZE(count), L"%u", (unsigned)items.size());
    BOOL sent = FtpBridgeWriteLine(pipe, L"MKTICKET") && FtpBridgeWriteLine(pipe, site) && FtpBridgeWriteLine(pipe, count);
    for (size_t i = 0; sent && i < items.size(); ++i)
    {
        WCHAR line[2048] = {};
        StringCchPrintfW(line, ARRAYSIZE(line), L"%s\t%s\t%llu\t%lu\t%d",
                         items[i].remote.c_str(), items[i].name.c_str(),
                         (unsigned long long)items[i].size, (unsigned long)items[i].mtime,
                         (int)items[i].isFolder);
        sent = FtpBridgeWriteLine(pipe, line);
    }
    std::string reply;
    BOOL got = sent && FtpBridgeReadReply(pipe, reply, 15000);
    CloseHandle(pipe);
    if (!got || reply.rfind("OK ", 0) != 0)
    {
        ProbeLog(L"[TICKET] MKTICKET FAILED site='%s' n=%u reply='%hs'", site, (unsigned)items.size(), reply.c_str());
        return FALSE;
    }
    jobId = reply.substr(3);
    while (!jobId.empty() && (jobId.back() == '\r' || jobId.back() == '\n')) jobId.pop_back();
    ProbeLog(L"[TICKET] MKTICKET ok site='%s' n=%u job=%hs", site, (unsigned)items.size(), jobId.c_str());
    return !jobId.empty();
}

// 直传流：让常驻服务把远程文件**直接**以字节写回同一个管道（DLL 的 IStream 直接读），
// 不再落本地临时文件 —— 目标文件由 Explorer 直接写，省掉一次完整拷贝与一份磁盘占用。
// 协议：写 FETCHSTREAM/site/remote/batchId → 回一行 `OK <jobId>`（或 `FAIL: ...`）
// → 之后管道上就是原始字节，直到服务关闭管道。
// 注意：**头一行必须逐字节读** —— 用 FtpBridgeReadReply 会一次读 512 字节，
// 把紧随其后的文件数据一起吞掉。
inline BOOL FtpBridgeStreamStart(PCWSTR site, PCWSTR remote, PCWSTR batchId,
                                 HANDLE &pipeOut, std::string &jobId, std::string &error)
{
    pipeOut = INVALID_HANDLE_VALUE;
    jobId.clear();
    error.clear();
    HANDLE pipe = FtpBridgeOpenPipe();
    if (pipe == INVALID_HANDLE_VALUE)
    {
        error = "bridge unavailable";
        ProbeLog(L"[DL] stream: bridge unavailable site='%s'", site ? site : L"");
        return FALSE;
    }
    BOOL sent = FtpBridgeWriteLine(pipe, L"FETCHSTREAM") &&
                FtpBridgeWriteLine(pipe, site ? site : L"") &&
                FtpBridgeWriteLine(pipe, remote ? remote : L"") &&
                FtpBridgeWriteLine(pipe, (batchId && batchId[0]) ? batchId : L"-");
    if (!sent)
    {
        error = "write failed";
        CloseHandle(pipe);
        return FALSE;
    }
    std::string line;
    const ULONGLONG deadline = GetTickCount64() + 60000;
    while (GetTickCount64() < deadline && line.size() < 256)
    {
        DWORD avail = 0;
        if (!PeekNamedPipe(pipe, NULL, 0, NULL, &avail, NULL)) break;   // 服务关了连接
        if (avail == 0) { Sleep(10); continue; }
        char c = 0; DWORD got = 0;
        if (!ReadFile(pipe, &c, 1, &got, NULL) || got != 1) break;
        if (c == '\n') break;
        if (c != '\r') line.push_back(c);
    }
    if (line.rfind("OK ", 0) != 0)
    {
        error = line.empty() ? "no reply" : line;
        ProbeLog(L"[DL] stream start FAILED site='%s' remote='%s' reply='%hs'",
                 site ? site : L"", remote ? remote : L"", line.c_str());
        CloseHandle(pipe);
        return FALSE;
    }
    jobId = line.substr(3);
    pipeOut = pipe;
    ProbeLog(L"[DL] stream start ok site='%s' remote='%s' job=%hs", site ? site : L"", remote ? remote : L"", jobId.c_str());
    return TRUE;
}

// 上传：把本地文件送到远程（粘贴 / 编辑回写 / 跨站点复制的上传段）。
// 与 FETCH 走完全相同的"发起 + 轮询 + 取消"链路，只是 op 为 PUT；
// 目标远程路径 = remote，本地源文件 = local。
inline FtpBridgeFetchState FtpBridgePut(PCWSTR site, PCWSTR remote, PCWSTR local, PCWSTR batchId, std::string &response)
{
    return FtpBridgeFetchWait(L"PUT", site, remote, local, batchId, response);
}
// 递归修改权限：走常驻服务（与 DELETE 同一条路）。
// 为什么不能在这里同步跑 CLI：属性页的「确定」在 Explorer 的 UI 线程上，树一大就整窗卡死，
// 而且 RunCli 有 30 秒超时会把 CLI 直接杀掉（大目录必然超时，改到一半就断）。
// 交给常驻服务后：遍历跑在它自己的线程上，带进度窗口和「取消」，我们只在完成回调里刷新视图。
inline BOOL FtpBridgeChmod(PCWSTR site, PCWSTR path, PCWSTR modeOctal, BOOL recursive, std::string &response)
{
    response.clear();
    const WCHAR pipeName[] = L"\\\\.\\pipe\\ExplorerRemoteFs.Bridge.v1";
    HANDLE pipe = INVALID_HANDLE_VALUE;
    DWORD lastError = ERROR_SUCCESS;
    for (int attempt = 0; attempt < 3; ++attempt)
    {
        pipe = CreateFileW(pipeName, GENERIC_READ | GENERIC_WRITE, 0, NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
        if (pipe != INVALID_HANDLE_VALUE) break;
        lastError = GetLastError();
        if (lastError != ERROR_PIPE_BUSY || !WaitNamedPipeW(pipeName, 5000)) break;
    }
    if (pipe == INVALID_HANDLE_VALUE)
    {
        ProbeLog(L"[TERM] resident chmod bridge unavailable site='%s' path='%s' err=%lu",
                 site ? site : L"", path ? path : L"", lastError);
        return FALSE;
    }

    BOOL sent = FtpBridgeWriteLine(pipe, L"CHMOD") &&
                FtpBridgeWriteLine(pipe, site ? site : L"") &&
                FtpBridgeWriteLine(pipe, path ? path : L"/") &&
                FtpBridgeWriteLine(pipe, modeOctal ? modeOctal : L"644") &&
                FtpBridgeWriteLine(pipe, recursive ? L"1" : L"0");
    const ULONGLONG deadline = GetTickCount64() + 30ull * 60ull * 1000ull;
    if (sent)
    {
        while (GetTickCount64() < deadline)
        {
            DWORD avail = 0;
            if (!PeekNamedPipe(pipe, NULL, 0, NULL, &avail, NULL)) break;
            if (avail > 0)
            {
                char buf[1024]; DWORD got = 0;
                if (!ReadFile(pipe, buf, sizeof(buf), &got, NULL) || got == 0) break;
                response.append(buf, got);
                if (response.find('\n') != std::string::npos) break;
            }
            else Sleep(25);
        }
    }
    CloseHandle(pipe);
    BOOL ok = sent && response.rfind("OK", 0) == 0;
    ProbeLog(L"[TERM] resident chmod bridge site='%s' path='%s' mode=%s recursive=%d sent=%d ok=%d reply='%hs'",
             site ? site : L"", path ? path : L"/", modeOctal ? modeOctal : L"?", recursive, sent, ok, response.c_str());
    return ok;
}

// Tell the resident bridge service to drop its listing cache for one site
// ("*" = all). Best effort and FIRE-AND-FORGET: if the service is not running
// this is a no-op, and no reply is ever awaited — the bridge LIST cache TTL is
// only 1s anyway, so a missed clear self-heals on the next refresh.
//
// This routine runs on the Explorer UI thread (menu commands). It MUST never
// block on a server reply: any unexpected server-side stall would freeze
// Explorer. Write the three request lines and close; the server consumes them
// from its own instance and drops the cache entries.
inline void FtpBridgeClearCache(PCWSTR site)
{
    const WCHAR pipeName[] = L"\\\\.\\pipe\\ExplorerRemoteFs.Bridge.v1";
    HANDLE pipe = CreateFileW(pipeName, GENERIC_READ | GENERIC_WRITE, 0, NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (pipe == INVALID_HANDLE_VALUE) return;
    BOOL ok = FtpBridgeWriteLine(pipe, L"CACHE-CLEAR") &&
              FtpBridgeWriteLine(pipe, (site && site[0]) ? site : L"*") &&
              FtpBridgeWriteLine(pipe, L"");   // 3rd line: the server's reader expects three lines
    ProbeLog(L"[BRIDGE] cache-clear site='%s' sent=%d", site ? site : L"*", ok);
    CloseHandle(pipe);
}
typedef struct
{
    DWORD   dwMode;
    ULONGLONG dwSize;
    DWORD   dwMtime;
    DWORD   dwUid;      // 0xFFFFFFFF = unknown; 0 (root) is a VALID value
    DWORD   dwGid;
    BOOL    fIsFolder;
    BOOL    fIsSymlink;
    // 服务器时区偏移（分钟），-1 = 未探测；「服务器时区」显示口径要用（见 TimeDisplay.h）。
    // 放在末尾：这个结构体会按 sizeof 直接当 blob 存进磁盘缓存，
    // 加字段后大小变化会让旧 blob 被判为格式不符而丢弃重建（FtpDiskCacheLoad 里有校验）。
    int     serverOffsetMinutes;
    // 符号链接的目标类型没判定出来（跟随 STAT 超预算，通常是目标在未挂载的盘上）。
    // 双击这类条目不能下载，要先问用户"继续解析还是取消"（见 OpenRemote）。
    // 放在结构体末尾：它按 sizeof 直接当 blob 存磁盘缓存，加字段会让旧 blob 失效重建，
    // 这正是我们要的（旧缓存里没有这个信息，重建一次就好）。
    BOOL    fUnresolved;
    WCHAR   szOwner[40];
    WCHAR   szGroup[40];
    WCHAR   szName[MAX_PATH];
} FTPENTRY;

// fwd：定义在后面的缓存区。这里只查**内存**快照，不读磁盘、不发网络 ——
// 这个判断发生在 Explorer 的同步双击路径上，不能有任何等待。
inline BOOL FtpCachePeekAll(PCWSTR site, PCWSTR path, std::vector<FTPENTRY> &out, ULONGLONG *ageMsOut);

// 双击前的判断：这个条目是不是"目标类型没判定出来"的符号链接。
// 是的话不能下载（下载会等十几秒再弹一个含糊的错误），要先问用户是否继续解析。
inline BOOL FtpIsUnresolvedLink(PCWSTR site, PCWSTR folder, PCWSTR name)
{
    std::vector<FTPENTRY> items;
    ULONGLONG age = 0;
    if (!FtpCachePeekAll(site, folder, items, &age)) return FALSE;
    for (auto const &it : items)
        if (0 == StrCmp(it.szName, name)) return it.fIsSymlink && it.fUnresolved;
    return FALSE;
}

struct FtpCacheEntry
{
    WCHAR site[64];
    WCHAR path[600];
    ULONGLONG tick;
    std::vector<FTPENTRY> items;
};

inline std::vector<FtpCacheEntry> &FtpCacheEntries()
{
    static std::vector<FtpCacheEntry> v;
    return v;
}
inline SRWLOCK &FtpCacheLock()
{
    static SRWLOCK l = SRWLOCK_INIT;
    return l;
}

// ── 缓存新鲜期（2026-09-18 修"缓存不持久化"）────────────────────────────────
// 内存 TTL 原来是 30 秒：实测同一目录每 30 秒必然重拉一次远程 LIST（日志里两次
// [BRIDGE] 的间隔是 30703 / 34750 ms，正好卡在悬崖上），而用户从进目录到离开通常
// 远超 30 秒 —— 于是"刚刚才看过"的目录也一直在重拉。改成 5 分钟：正确性由
// "写操作后的精确失效 + 后台预取"保证，TTL 只用来兜住"别人在远端改了东西"。
//
// 磁盘 TTL 原来也是 30 秒，而且过期直接 DeleteFileW —— 这是"缓存不持久化"的根因：
// 磁盘条目与内存条目是**同一时刻**写入的（FtpCacheStore 一次写两边），
// 所以磁盘条目年龄恒 ≥ 内存条目年龄，磁盘层永远不可能比内存层活得更久，落盘等于白做。
// 现在磁盘快照不再因为"老"被删，只在超过 FtpCacheDiskMaxAgeMs() 后不再用于首屏。
#define FTP_CACHE_MAX_DIRS          128                    // 内存里最多保留多少个目录快照

// ── 缓存时长全部可设置（2026-09-21）──────────────────────────────────────
// HKCU\Software\ExplorerRemoteFs 下：
//   DirCacheTtlMinutes      内存新鲜期（分钟，默认 5，范围 1~1440）
//   DirCacheDiskMaxAgeHours 磁盘快照可用于首屏的上限（小时，默认 24，范围 1~720）
//   DirCacheRevalidateSeconds 首屏快照超龄多少秒就后台强制重验（默认 60，范围 0~3600；
//                           0 = 关闭自动重验：导航永不 LIST，只靠手动刷新/MRU）
// 设置页写这三个值；30 秒重读一次，改完最多 30 秒生效，不用重启 Explorer。
inline DWORD ErfRegDword(PCWSTR name, DWORD def)
{
    HKEY k = NULL;
    DWORD v = def, cb = sizeof(v), type = 0;
    if (ERROR_SUCCESS == RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\ExplorerRemoteFs", 0, KEY_READ, &k))
    {
        if (ERROR_SUCCESS != RegQueryValueExW(k, name, NULL, &type, (LPBYTE)&v, &cb) || type != REG_DWORD)
            v = def;
        RegCloseKey(k);
    }
    return v;
}
inline ULONGLONG ErfRegDwordClamped(PCWSTR name, DWORD def, DWORD lo, DWORD hi)
{
    DWORD v = ErfRegDword(name, def);
    if (v < lo) v = lo;
    if (v > hi) v = hi;
    return v;
}
inline ULONGLONG FtpCacheTtlMs()
{
    static ULONGLONG s_v = 0, s_t = 0;
    ULONGLONG now = GetTickCount64();
    if (!s_v || now - s_t > 30000) { s_v = ErfRegDwordClamped(L"DirCacheTtlMinutes", 5, 1, 1440) * 60000ULL; s_t = now; }
    return s_v;
}
inline ULONGLONG FtpCacheDiskMaxAgeMs()
{
    static ULONGLONG s_v = 0, s_t = 0;
    ULONGLONG now = GetTickCount64();
    if (!s_v || now - s_t > 30000) { s_v = ErfRegDwordClamped(L"DirCacheDiskMaxAgeHours", 24, 1, 720) * 3600000ULL; s_t = now; }
    return s_v;
}
inline ULONGLONG FtpCacheRevalidateMs()
{
    static ULONGLONG s_v = 0, s_t = 0;
    static bool s_init = false;
    ULONGLONG now = GetTickCount64();
    if (!s_init || now - s_t > 30000) { s_v = ErfRegDwordClamped(L"DirCacheRevalidateSeconds", 60, 0, 3600) * 1000ULL; s_t = now; s_init = true; }
    return s_v;
}


// ── wsl 实时模式：按"加载耗时"决定目录是否值得缓存（2026-10-03 拍板）────────
// 快目录不缓存（每次枚举实时 LIST，保持"本地存储体验"）；加载耗时 ≥ 阈值的目录
// 才值得缓存，POSIX 元数据一并进缓存——大目录自然落进两段式。阈值可调：
// HKCU\Software\ExplorerRemoteFs\WslCacheWorthyMs（默认 1000ms，0 = 永不缓存）。
// worthy 集合是会话内的；磁盘上有某目录的快照，本身就是"上个会话认定它值得缓存"
// 的凭证——首屏照常吃快照 + 超龄重验，无需跨会话持久化这个标记。
inline ULONGLONG FtpWslCacheWorthyMs()
{
    static ULONGLONG s_v = 0, s_t = 0;
    ULONGLONG now = GetTickCount64();
    if (!s_v || now - s_t > 30000) { s_v = ErfRegDwordClamped(L"WslCacheWorthyMs", 1000, 0, 60000); s_t = now; }
    return s_v;
}
inline std::unordered_set<std::wstring> &FtpWslWorthySet()
{
    static std::unordered_set<std::wstring> v;
    return v;
}
inline SRWLOCK &FtpWslWorthyLock()
{
    static SRWLOCK l = SRWLOCK_INIT;
    return l;
}
inline std::wstring FtpWslWorthyKey(PCWSTR site, PCWSTR path)
{
    std::wstring k(site ? site : L"");
    k += L'|';
    k += (path && path[0]) ? path : L"/";
    return k;
}
inline void FtpWslMarkCacheWorthy(PCWSTR site, PCWSTR path)
{
    AcquireSRWLockExclusive(&FtpWslWorthyLock());
    FtpWslWorthySet().insert(FtpWslWorthyKey(site, path));
    ReleaseSRWLockExclusive(&FtpWslWorthyLock());
}
inline BOOL FtpWslIsCacheWorthy(PCWSTR site, PCWSTR path)
{
    AcquireSRWLockShared(&FtpWslWorthyLock());
    BOOL found = FtpWslWorthySet().count(FtpWslWorthyKey(site, path)) > 0;
    ReleaseSRWLockShared(&FtpWslWorthyLock());
    return found;
}

// v2 (2026-09-20): carries the site+folder identity so a load NEVER serves a
// listing that belongs to another key. v1 files (case-folded-hash era) are
// rejected on load and deleted: accepting them would re-serve B listing for b.
struct FtpDiskCacheHeader { DWORD magic; DWORD version; DWORD count; WCHAR site[64]; WCHAR folder[600]; };
inline BOOL FtpMetadataCacheDirectory(PWSTR out, UINT cch)
{
    if (!out || !cch) return FALSE; out[0] = 0; DWORD cb = cch * sizeof(WCHAR);
    if (RegGetValueW(HKEY_CURRENT_USER, L"Software\\ExplorerRemoteFs", L"MetadataCachePath", RRF_RT_REG_SZ, NULL, out, &cb) != ERROR_SUCCESS || !out[0]) {
        WCHAR local[MAX_PATH] = {}; if (FAILED(SHGetFolderPathW(NULL, CSIDL_LOCAL_APPDATA, NULL, 0, local))) return FALSE;
        if (FAILED(StringCchPrintfW(out, cch, L"%s\\ExplorerRemoteFs\\MetadataCache", local))) return FALSE;
    }
    if (!PathIsDirectoryW(out)) SHCreateDirectoryExW(NULL, out, NULL);
    return PathIsDirectoryW(out);
}
inline ULONGLONG FtpMetadataCacheHash(PCWSTR site, PCWSTR path)
{
    // NOTE (2026-09-20): NO case folding here. Remote paths are case-sensitive
    // (Linux servers); the old tolower folded "B" and "b" onto ONE cache file,
    // so navigating to b showed B stale listing. Site names keep their own
    // comparison rules at lookup time; the file name must distinguish every key.
    ULONGLONG h = 1469598103934665603ULL; const WCHAR *parts[] = { site ? site : L"", L"|", (path && path[0]) ? path : L"/" };
    for (int i = 0; i < 3; ++i) for (const WCHAR *p = parts[i]; *p; ++p) { h ^= (ULONGLONG)(*p); h *= 1099511628211ULL; }
    return h;
}
inline BOOL FtpMetadataCacheFile(PCWSTR site, PCWSTR path, PWSTR out, UINT cch)
{
    WCHAR dir[MAX_PATH] = {}; if (!FtpMetadataCacheDirectory(dir, ARRAYSIZE(dir))) return FALSE;
    return SUCCEEDED(StringCchPrintfW(out, cch, L"%s\\ExplorerRemoteFs-meta-%016llX.bin", dir, FtpMetadataCacheHash(site, path)));
}
// 一次性清理旧版"一个目录一个 .bin"的遗留文件（缓存而已，删了会自动重拉）。
inline void FtpLegacyCacheSweep()
{
    WCHAR dir[MAX_PATH] = {}, pattern[MAX_PATH] = {};
    if (!FtpMetadataCacheDirectory(dir, ARRAYSIZE(dir))) return;
    if (FAILED(StringCchPrintfW(pattern, ARRAYSIZE(pattern), L"%s\\ExplorerRemoteFs-meta-*.bin", dir))) return;
    WIN32_FIND_DATAW data = {}; HANDLE find = FindFirstFileW(pattern, &data);
    if (find == INVALID_HANDLE_VALUE) return;
    int removed = 0;
    do
    {
        WCHAR file[MAX_PATH] = {};
        if (SUCCEEDED(StringCchPrintfW(file, ARRAYSIZE(file), L"%s\\%s", dir, data.cFileName)) && DeleteFileW(file)) removed++;
    } while (FindNextFileW(find, &data));
    FindClose(find);
    if (removed) ProbeLog(L"[DB] legacy .bin cache files removed n=%d", removed);
}

// ── 目录缓存的存储层：SQLite（2026-09-20 起）──────────────────────────────
// 以前是"一个目录一个 .bin 文件"，散落一目录；现在统一进
//   <MetadataCachePath>\erf-cache.db
// 的 dir_cache 表（主键 site+path）：存取都是索引点查，快、好清理、好统计。
// 同一张库里还有服务侧写的 tickets / ticket_items（票据记录），一个库两用。
#include "third_party/sqlite/sqlite3.h"

inline std::string FtpUtf8(PCWSTR w)
{
    if (!w) return std::string();
    int n = WideCharToMultiByte(CP_UTF8, 0, w, -1, NULL, 0, NULL, NULL);
    if (n <= 1) return std::string();
    std::string s((size_t)n - 1, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w, -1, &s[0], n, NULL, NULL);
    return s;
}
inline SRWLOCK &FtpDbLock() { static SRWLOCK lock = SRWLOCK_INIT; return lock; }

// 目录快照库：懒打开、**同进程共享一个长连接**（SQLITE_OPEN_FULLMUTEX：任意线程都安全）。
// 2026-10-17 我把它改成"随用随开随关"来消除文件占用，实测是错的：每次打开都要重设连接级
// PRAGMA、每次都要新建/关闭 WAL 与 SHM，列目录和滚动都走这条路 → 用户实测每个环节都明显变慢。
// 正确分工是：占用问题交给"库文件不该被当作要删的对象"（设置里清空缓存改成 DELETE 表内容，
// 见服务侧 CACHE-CLEAR），日志则用 FILE_SHARE_DELETE 打开所以随时可删（见 ProbeLog.h）。
// 状态放在访问器里（而不是 FtpDb 函数内局部 static）：epoch 释放钩子（见
// FtpCacheReleaseForEpoch）需要从函数外关掉长连接并复位状态。
inline sqlite3 *&FtpDbSlot() { static sqlite3 *v = NULL; return v; }
inline LONG &FtpDbStateSlot() { static LONG v = 0; return v; }
inline sqlite3 *FtpDb()
{
    if (FtpDbStateSlot() != 0) return (FtpDbStateSlot() == 1) ? FtpDbSlot() : NULL;
    AcquireSRWLockExclusive(&FtpDbLock());
    if (FtpDbStateSlot() == 0)
    {
        FtpDbStateSlot() = -1;
        WCHAR dir[MAX_PATH] = {}, file[MAX_PATH] = {};
        if (FtpMetadataCacheDirectory(dir, ARRAYSIZE(dir)) &&
            SUCCEEDED(StringCchPrintfW(file, ARRAYSIZE(file), L"%s\\erf-cache.db", dir)))
        {
            // 历史路径修正：这里曾写成 L"%s\erf-cache.db" —— \e 是无效转义，MSVC 按
            // 'e' 处理丢掉分隔符，库一直落在 "<缓存目录>erf-cache.db"（父目录里、名字
            // 拼坏）。首次以正确路径打开时把旧库（连同 WAL/SHM 伴生文件）整体搬过来，
            // 保住里面的 dir_cache 快照与 tickets 记录；搬不动（被旧版本占用）就用新库，
            // 旧文件留作垃圾，无害。
            {
                WCHAR oldDb[MAX_PATH] = {}, oldWal[MAX_PATH] = {}, oldShm[MAX_PATH] = {};
                WCHAR newWal[MAX_PATH] = {}, newShm[MAX_PATH] = {};
                if (SUCCEEDED(StringCchPrintfW(oldDb, ARRAYSIZE(oldDb), L"%serf-cache.db", dir)) &&
                    SUCCEEDED(StringCchPrintfW(oldWal, ARRAYSIZE(oldWal), L"%serf-cache.db-wal", dir)) &&
                    SUCCEEDED(StringCchPrintfW(oldShm, ARRAYSIZE(oldShm), L"%serf-cache.db-shm", dir)) &&
                    SUCCEEDED(StringCchPrintfW(newWal, ARRAYSIZE(newWal), L"%s\\erf-cache.db-wal", dir)) &&
                    SUCCEEDED(StringCchPrintfW(newShm, ARRAYSIZE(newShm), L"%s\\erf-cache.db-shm", dir)) &&
                    PathFileExistsW(oldDb) && !PathFileExistsW(file))
                {
                    MoveFileW(oldWal, newWal);
                    MoveFileW(oldShm, newShm);
                    if (MoveFileW(oldDb, file))
                        ProbeLog(L"[DB] 迁移旧缓存库：'%s' -> '%s'", oldDb, file);
                }
            }
            std::string path = FtpUtf8(file);
            sqlite3 *db = NULL;
            if (path.size() &&
                sqlite3_open_v2(path.c_str(), &db,
                                SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_FULLMUTEX, NULL) == SQLITE_OK)
            {
                sqlite3_busy_timeout(db, 4000);
                static const char kSchema[] =
                    "PRAGMA journal_mode=WAL;"
                    "PRAGMA synchronous=NORMAL;"
                    "PRAGMA temp_store=MEMORY;"
                    "CREATE TABLE IF NOT EXISTS dir_cache("
                    "  site TEXT NOT NULL, path TEXT NOT NULL, tick INTEGER NOT NULL,"
                    "  items BLOB NOT NULL, PRIMARY KEY(site, path));"
                    "CREATE TABLE IF NOT EXISTS tickets("
                    "  job_id TEXT PRIMARY KEY, created INTEGER NOT NULL, direction TEXT NOT NULL,"
                    "  last_dest TEXT NOT NULL DEFAULT '', done_files TEXT NOT NULL DEFAULT '');"
                    "CREATE TABLE IF NOT EXISTS ticket_items("
                    "  job_id TEXT NOT NULL, idx INTEGER NOT NULL, site TEXT NOT NULL, remote TEXT NOT NULL,"
                    "  name TEXT NOT NULL, size INTEGER NOT NULL, mtime INTEGER NOT NULL,"
                    "  is_folder INTEGER NOT NULL, PRIMARY KEY(job_id, idx));";
                char *err = NULL;
                if (sqlite3_exec(db, kSchema, NULL, NULL, &err) == SQLITE_OK)
                {
                    FtpDbSlot() = db; FtpDbStateSlot() = 1;
                    // ── 结构体布局校验（2026-12-05）─────────────────────────────
                    // dir_cache 的 items 列是 FTPENTRY 的原始 blob，读的时候只看
                    // "字节数能被 sizeof 整除"。给结构体加字段后这条判断不够：
                    // 旧 blob 的条数恰好是新 sizeof 的倍数时，会被**错位解析**，
                    // 界面上就是一堆乱码文件名（正是我们这轮要消灭的现象）。
                    // 用 PRAGMA user_version 记住写这块数据时的 sizeof，变了就整表清掉。
                    {
                        int stored = 0;
                        sqlite3_stmt *verSt = NULL;
                        if (sqlite3_prepare_v2(db, "PRAGMA user_version", -1, &verSt, NULL) == SQLITE_OK &&
                            sqlite3_step(verSt) == SQLITE_ROW)
                            stored = sqlite3_column_int(verSt, 0);
                        sqlite3_finalize(verSt);
                        if (stored != (int)sizeof(FTPENTRY))
                        {
                            sqlite3_exec(db, "DELETE FROM dir_cache;", NULL, NULL, NULL);
                            char verSql[64];
                            StringCchPrintfA(verSql, ARRAYSIZE(verSql), "PRAGMA user_version=%d;", (int)sizeof(FTPENTRY));
                            sqlite3_exec(db, verSql, NULL, NULL, NULL);
                            ProbeLog(L"[DB] FTPENTRY 布局变化（sizeof=%d，原 %d），已清空 dir_cache",
                                     (int)sizeof(FTPENTRY), stored);
                        }
                    }
                    FtpLegacyCacheSweep();
                }
                else
                {
                    ProbeLog(L"[DB] schema failed: %hs", err ? err : "?");
                    sqlite3_free(err);
                    sqlite3_close(db);
                }
            }
            else
            {
                ProbeLog(L"[DB] open failed: %hs", db ? sqlite3_errmsg(db) : "");
                if (db) sqlite3_close(db);
            }
        }
    }
    ReleaseSRWLockExclusive(&FtpDbLock());
    return (FtpDbStateSlot() == 1) ? FtpDbSlot() : NULL;
}

// maxAgeMs = 0 表示不限年龄；>0 且超龄时返回 FALSE，但**绝不删行**（见上面
// FtpCacheTtlMs() 的说明：过期即删会让磁盘层永远追不上内存层）。ageMsOut 回传年龄。
inline BOOL FtpDiskCacheLoad(PCWSTR site, PCWSTR path, std::vector<FTPENTRY> &items,
                             ULONGLONG maxAgeMs = 0, ULONGLONG *ageMsOut = NULL)
{
    items.clear(); if (ageMsOut) *ageMsOut = 0;

    sqlite3 *db = FtpDb(); if (!db) return FALSE;
    sqlite3_stmt *st = NULL;
    if (sqlite3_prepare_v2(db, "SELECT tick, items FROM dir_cache WHERE site=?1 AND path=?2",
                           -1, &st, NULL) != SQLITE_OK) return FALSE;
    std::string sSite = FtpUtf8(site ? site : L"");
    std::string sPath = FtpUtf8((path && path[0]) ? path : L"/");
    sqlite3_bind_text(st, 1, sSite.c_str(), (int)sSite.size(), SQLITE_STATIC);
    sqlite3_bind_text(st, 2, sPath.c_str(), (int)sPath.size(), SQLITE_STATIC);
    BOOL ok = FALSE, corrupt = FALSE;
    if (sqlite3_step(st) == SQLITE_ROW)
    {
        sqlite3_int64 tick = sqlite3_column_int64(st, 0);
        int bytes = sqlite3_column_bytes(st, 1);
        const void *blob = sqlite3_column_blob(st, 1);
        FILETIME ft = {}; GetSystemTimeAsFileTime(&ft);
        ULARGE_INTEGER now = {}, written = {}; now.LowPart = ft.dwLowDateTime; now.HighPart = ft.dwHighDateTime;
        written.QuadPart = (ULONGLONG)tick;
        ULONGLONG ageMs = (now.QuadPart > written.QuadPart) ? ((now.QuadPart - written.QuadPart) / 10000ULL) : 0ULL;
        if (ageMsOut) *ageMsOut = ageMs;
        if (bytes < 0 || (bytes % (int)sizeof(FTPENTRY)) != 0 ||
            (bytes / (int)sizeof(FTPENTRY)) > 100000 || (bytes > 0 && !blob))
        {
            corrupt = TRUE;             // 坏行：删掉，让下次重新拉
        }
        else if (maxAgeMs && ageMs > maxAgeMs)
        {
            ok = FALSE;                 // 超龄：**不删**
        }
        else
        {
            if (bytes > 0)
            {
                items.resize((size_t)(bytes / (int)sizeof(FTPENTRY)));
                memcpy(items.data(), blob, (size_t)bytes);
            }
            ok = TRUE;
        }
    }
    sqlite3_finalize(st);
    if (corrupt)
    {
        sqlite3_stmt *del = NULL;
        if (sqlite3_prepare_v2(db, "DELETE FROM dir_cache WHERE site=?1 AND path=?2", -1, &del, NULL) == SQLITE_OK)
        {
            sqlite3_bind_text(del, 1, sSite.c_str(), (int)sSite.size(), SQLITE_STATIC);
            sqlite3_bind_text(del, 2, sPath.c_str(), (int)sPath.size(), SQLITE_STATIC);
            sqlite3_step(del);
        }
        sqlite3_finalize(del);
        items.clear();
    }
    return ok;
}
inline void FtpDiskCacheStore(PCWSTR site, PCWSTR path, const FTPENTRY *items, int count)
{
    // wsl 站点：只有"值得缓存"（加载耗时达 WslCacheWorthyMs）的目录才落盘——
    // 快目录全实时、不落盘；落了盘的快照（含补齐后的 POSIX）就是"上个会话认定
    // 它值得缓存"的凭证，首屏照常吃。
    if (FtpSiteIsWsl(site) && !FtpWslIsCacheWorthy(site, path)) return;
    if (count < 0 || count > 100000 || (count && !items)) return;
    sqlite3 *db = FtpDb(); if (!db) return;
    sqlite3_stmt *st = NULL;
    if (sqlite3_prepare_v2(db,
            "INSERT INTO dir_cache(site, path, tick, items) VALUES(?1, ?2, ?3, ?4) "
            "ON CONFLICT(site, path) DO UPDATE SET tick=excluded.tick, items=excluded.items",
            -1, &st, NULL) != SQLITE_OK) return;
    FILETIME ft = {}; GetSystemTimeAsFileTime(&ft);
    ULARGE_INTEGER now = {}; now.LowPart = ft.dwLowDateTime; now.HighPart = ft.dwHighDateTime;
    std::string sSite = FtpUtf8(site ? site : L"");
    std::string sPath = FtpUtf8((path && path[0]) ? path : L"/");
    sqlite3_bind_text(st, 1, sSite.c_str(), (int)sSite.size(), SQLITE_STATIC);
    sqlite3_bind_text(st, 2, sPath.c_str(), (int)sPath.size(), SQLITE_STATIC);
    sqlite3_bind_int64(st, 3, (sqlite3_int64)now.QuadPart);
    if (count) sqlite3_bind_blob(st, 4, items, count * (int)sizeof(FTPENTRY), SQLITE_STATIC);
    else sqlite3_bind_zeroblob(st, 4, 0);      // 空目录也是一个有效结果
    sqlite3_step(st);
    sqlite3_finalize(st);
}
inline void FtpDiskCacheClear()
{
    sqlite3 *db = FtpDb();
    if (db) sqlite3_exec(db, "DELETE FROM dir_cache", NULL, NULL, NULL);
    FtpLegacyCacheSweep();      // 顺带清掉旧版遗留文件（正常情况下 FtpDb 初始化时已经清过）
}
inline void FtpCacheClear()
{
    ProbeLog(L"[CACHE] clear: mem lock enter");
    AcquireSRWLockExclusive(&FtpCacheLock()); FtpCacheEntries().clear(); ReleaseSRWLockExclusive(&FtpCacheLock());
    ProbeLog(L"[CACHE] clear: mem done");
    FtpDiskCacheClear();
    ProbeLog(L"[CACHE] clear: disk done");
    // NOTE (2026-09-03): FtpBridgeClearCache() was REMOVED from this path. A
    // synchronous pipe call here proved to be the Explorer freeze: when the
    // resident bridge is busy/stalled, CreateFile/WriteFile on the named pipe
    // blocks the UI thread forever (seen in logs: 'disk done' logged, 'bridge
    // done' never). The bridge LIST cache TTL is only 1s, so a missed clear
    // self-heals on the next refresh; freshness is not worth a hang.
}

// ── 缓存 epoch 的 DLL 侧（配套 ProbeLog.h 的 ErfCacheEpochTick）────────────
// 设置里「清空目录缓存」＝ 服务侧 CACHE-CLEAR 清表内容（本就无需删文件）+ 客户端
// BumpCacheEpoch 把注册表 CacheEpoch 加一。本进程在枚举活动点看到变化走到这里：
// 清内存列表缓存 + 关 sqlite 长连接（下次 FtpDb() 惰性重开）。**不**为了删表而重开库
// —— 表内容服务侧已 DELETE 过。此前这套机制三个环节（客户端 bump / DLL tick / 钩子
// 注册）在 10-17 前后的重构里全部断线，加上 DLL 一直用着拼错路径的另一个库文件，
// 两件事叠加成了用户实测的「清缓存必须关 explorer、上解锁软件才能删」。
inline void FtpCacheReleaseForEpoch()
{
    AcquireSRWLockExclusive(&FtpCacheLock());
    FtpCacheEntries().clear();
    ReleaseSRWLockExclusive(&FtpCacheLock());
    AcquireSRWLockExclusive(&FtpDbLock());
    if (FtpDbStateSlot() == 1 && FtpDbSlot())
    {
        sqlite3_close_v2(FtpDbSlot());
        FtpDbSlot() = NULL;
        FtpDbStateSlot() = 0;   // 复位为"未尝试"：下次 FtpDb() 惰性重开
    }
    ReleaseSRWLockExclusive(&FtpDbLock());
    ProbeLog(L"[CACHE] epoch：内存列表缓存已清、sqlite 长连接已关（下次使用重开）");
}
// 注册（幂等：每个包含本头的翻译单元各写一次同一个函数指针）。静态初始化发生在
// DLL 加载时，之后任何活动点上的 ErfCacheEpochTick 都能拿到钩子。
namespace { struct FtpEpochHookRegistrar { FtpEpochHookRegistrar() { ErfCacheReleaseHook() = FtpCacheReleaseForEpoch; } }; }
static FtpEpochHookRegistrar g_FtpEpochHookRegistrar;

// Post-mutation refresh, WinSCP-style (2026-09-03): PREFETCH the fresh listing
// into the metadata cache on a worker thread FIRST, then ask the shell to
// re-enumerate. A "clear cache then notify" ordering lets the view re-enumerate
// into an empty cache and can show an empty listing; prefetching guarantees the
// re-enumeration hits a ready cache and always shows the new state.
// Runs entirely off the caller's thread (cache clear + network fetch + notify).
inline BOOL FtpListCachedAll(PCWSTR site, PCWSTR path, std::vector<FTPENTRY> &out, bool waitForWarm = false);   // fwd (defined below)
inline BOOL FtpListForceRefresh(PCWSTR site, PCWSTR path, std::vector<FTPENTRY> &out);   // fwd (defined below)
struct FtpRefreshCtx
{
    WCHAR site[64];
    WCHAR folder[600];
    PIDLIST_ABSOLUTE pidl;
};
static DWORD WINAPI FtpRefreshThreadProc(LPVOID p)
{
    FtpRefreshCtx *c = static_cast<FtpRefreshCtx *>(p);
    FtpCacheClear();
    if (c->site[0] && c->folder[0])
    {
        std::vector<FTPENTRY> warm;
        FtpListCachedAll(c->site, c->folder, warm);   // real fetch -> fills the cache
        ProbeLog(L"[MUT] prefetch site='%s' path='%s' n=%u", c->site, c->folder, (UINT)warm.size());
    }
    if (c->pidl)
    {
        SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_IDLIST, (PCIDLIST_ABSOLUTE)c->pidl, NULL);
        ILFree(c->pidl);
    }
    delete c;
    DllRelease();
    return 0;
}
inline void FtpRefreshDirBackground(PCWSTR site, PCWSTR folder, PIDLIST_ABSOLUTE notifyPidl)
{
    FtpRefreshCtx *c = new (std::nothrow) FtpRefreshCtx{};
    if (!c) { FtpCacheClear(); return; }
    StringCchCopy(c->site, ARRAYSIZE(c->site), site ? site : L"");
    StringCchCopy(c->folder, ARRAYSIZE(c->folder), (folder && folder[0]) ? folder : L"/");
    c->pidl = notifyPidl ? ILCloneFull(notifyPidl) : NULL;
    DllAddRef();
    HANDLE h = CreateThread(NULL, 0, FtpRefreshThreadProc, c, 0, NULL);
    if (h) CloseHandle(h);
    else
    {
        DllRelease();
        if (c->pidl) ILFree(c->pidl);
        delete c;
        FtpCacheClear();
    }
}

// ---- optimistic in-memory patch of the cached listing (fast refresh) --------
// FTP answers a successful MKD/DELE/RNFR/STOR with success only (no metadata
// for the new item), but "success" is enough to patch the VIEWED directory's
// cache entry in place (remove/add/rename an item) so the immediate notify
// shows the change with zero network latency. A quiet background prefetch
// (FtpPrefetchQuiet) then REPLACES the cache with the real listing (accurate
// metadata) for later enumerations — FtpCacheStore already replaces the key.
inline void FtpCachePatchRemove(PCWSTR site, PCWSTR folder, PCWSTR name)
{
    if (!site || !site[0] || !folder || !name) return;
    AcquireSRWLockExclusive(&FtpCacheLock());
    for (auto &e : FtpCacheEntries())
        if (0 == StrCmp(e.site, site) && 0 == StrCmp(e.path, folder))
        {
            e.tick = GetTickCount64();
            e.items.erase(std::remove_if(e.items.begin(), e.items.end(),
                [&](FTPENTRY const &it) { return 0 == StrCmp(it.szName, name); }), e.items.end());
            break;
        }
    ReleaseSRWLockExclusive(&FtpCacheLock());
}
inline void FtpCachePatchAdd(PCWSTR site, PCWSTR folder, PCWSTR name, BOOL isFolder, ULONGLONG size)
{
    if (!site || !site[0] || !folder || !name) return;
    AcquireSRWLockExclusive(&FtpCacheLock());
    for (auto &e : FtpCacheEntries())
        if (0 == StrCmp(e.site, site) && 0 == StrCmp(e.path, folder))
        {
            bool exists = false;
            FTPENTRY sibling = {};   // inherit owner fields from a sibling when present
            for (auto &it : e.items)
            {
                if (0 == StrCmp(it.szName, name)) { exists = true; break; }
                if (!sibling.szOwner[0] && it.szOwner[0]) sibling = it;
            }
            if (!exists)
            {
                e.tick = GetTickCount64();
                FTPENTRY it = {};
                it.fIsFolder = isFolder;
                it.fIsSymlink = FALSE;
                it.dwSize = size;
                // Real Unix time (GetTickCount64()/1000 = uptime seconds ~ 1970).
                it.dwMtime = (DWORD)time(NULL);
                it.dwMode = isFolder ? 0x1FF : 0x1A4;             // 0777 / 0644 guess
                it.dwUid = sibling.szOwner[0] ? sibling.dwUid : 0xFFFFFFFF;
                it.dwGid = sibling.szOwner[0] ? sibling.dwGid : 0xFFFFFFFF;
                StringCchCopy(it.szOwner, ARRAYSIZE(it.szOwner), sibling.szOwner);
                StringCchCopy(it.szGroup, ARRAYSIZE(it.szGroup), sibling.szGroup);
                StringCchCopy(it.szName, ARRAYSIZE(it.szName), name);
                e.items.push_back(it);
            }
            break;
        }
    ReleaseSRWLockExclusive(&FtpCacheLock());
}
inline void FtpCachePatchRename(PCWSTR site, PCWSTR folder, PCWSTR oldName, PCWSTR newName)
{
    if (!site || !site[0] || !folder || !oldName || !newName) return;
    AcquireSRWLockExclusive(&FtpCacheLock());
    for (auto &e : FtpCacheEntries())
        if (0 == StrCmp(e.site, site) && 0 == StrCmp(e.path, folder))
        {
            e.tick = GetTickCount64();
            for (auto &it : e.items)
                if (0 == StrCmp(it.szName, oldName)) { StringCchCopy(it.szName, ARRAYSIZE(it.szName), newName); break; }
            break;
        }
    ReleaseSRWLockExclusive(&FtpCacheLock());
}

// ── wsl 混合站点（C1）两段式的第二段 ──────────────────────────────────────
// 解析 WSLSTAT 响应行 "POSIX\t<mode>\t<owner>\t<group>\t<完整远程路径>"。
// name 放最后且给完整路径：Linux 文件名里可以有 tab（罕见但合法），前四段切完
// 就不再切，basename 在这里取。mode 是 10 位 unix 字符串（stat %A，自带类型位）。
inline BOOL FtpParseWslStat(const std::string &text, std::vector<FTPENTRY> &out)
{
    out.clear();
    size_t pos = 0;
    while (pos < text.size())
    {
        size_t eol = text.find('\n', pos);
        std::string line = text.substr(pos, (eol == std::string::npos ? text.size() : eol) - pos);
        pos = (eol == std::string::npos) ? text.size() : eol + 1;
        if (!line.empty() && line.back() == '\r') line.pop_back();
        if (line.rfind("POSIX\t", 0) != 0) continue;
        std::string rest = line.substr(6);
        size_t t1 = rest.find('\t'); if (t1 == std::string::npos) continue;
        size_t t2 = rest.find('\t', t1 + 1); if (t2 == std::string::npos) continue;
        size_t t3 = rest.find('\t', t2 + 1); if (t3 == std::string::npos) continue;
        std::string mode = rest.substr(0, t1);
        if (mode.size() < 10) continue;
        std::string full = rest.substr(t3 + 1);
        size_t slash = full.find_last_of('/');
        std::string name = (slash == std::string::npos) ? full : full.substr(slash + 1);
        if (name.empty() || name == "." || name == "..") continue;
        FTPENTRY it = {};
        it.dwMode = 0;
        for (int i = 0; i < 9; ++i) if (mode[i + 1] != '-') it.dwMode |= (0400 >> i);
        it.fIsSymlink = (mode[0] == 'l') ? TRUE : FALSE;
        it.dwUid = 0xFFFFFFFF; it.dwGid = 0xFFFFFFFF;   // wsl.exe 这条路不取数字 uid/gid
        auto toWide = [&](const std::string &s2, WCHAR *dst, UINT cch)
        {
            int need = MultiByteToWideChar(CP_UTF8, 0, s2.c_str(), (int)s2.size(), NULL, 0);
            if (need <= 0 || need >= (int)cch) return;
            MultiByteToWideChar(CP_UTF8, 0, s2.c_str(), (int)s2.size(), dst, need);
        };
        toWide(rest.substr(t1 + 1, t2 - t1 - 1), it.szOwner, ARRAYSIZE(it.szOwner));
        toWide(rest.substr(t2 + 1, t3 - t2 - 1), it.szGroup, ARRAYSIZE(it.szGroup));
        toWide(name, it.szName, ARRAYSIZE(it.szName));
        if (!it.szName[0]) continue;
        out.push_back(it);
    }
    return TRUE;
}

// 只补 mode/owner/group/symlink（名字/大小/时间以 \\wsl$ 第一段为准 —— 那是真数据）。\
// 大目录防卡死（2026-10-03）：原"每条目 × 全量 posix 表"双循环 O(n²) 且全程持排他锁
// —— 主机实测 31ms/条 的平方级增长外推 10 万条是小时级，期间 UI 线程每次缓存读都
// 阻塞在这把锁上（explorer 冻结、SFTP 不走此 patch 故无恙）。改锁外建哈希索引。
// patch 完把整份快照落盘，让"补齐后"的版本也能活过 explorer 重启。
inline void FtpCachePatchPosix(PCWSTR site, PCWSTR folder, const std::vector<FTPENTRY> &posix)
{
    if (!site || !site[0]) return;
    PCWSTR key = (folder && folder[0]) ? folder : L"/";
    // 索引在锁外建：10 万条 POSIX 表建哈希也只要几十毫秒，不该占着排他锁干这事。
    std::unordered_map<std::wstring, const FTPENTRY *> posixByName;
    posixByName.reserve(posix.size() * 2);
    for (auto const &p : posix)
        posixByName.emplace(p.szName, &p);
    std::vector<FTPENTRY> snapshot;
    {
        AcquireSRWLockExclusive(&FtpCacheLock());
        for (auto &e : FtpCacheEntries())
            if (0 == StrCmp(e.site, site) && 0 == StrCmp(e.path, key))
            {
                e.tick = GetTickCount64();
                for (auto &it : e.items)
                {
                    auto hit = posixByName.find(it.szName);
                    if (hit == posixByName.end()) continue;
                    FTPENTRY const &p = *hit->second;
                    it.dwMode = p.dwMode;
                    it.fIsSymlink = p.fIsSymlink;
                    if (p.szOwner[0]) StringCchCopy(it.szOwner, ARRAYSIZE(it.szOwner), p.szOwner);
                    if (p.szGroup[0]) StringCchCopy(it.szGroup, ARRAYSIZE(it.szGroup), p.szGroup);
                }
                snapshot = e.items;
                break;
            }
        ReleaseSRWLockExclusive(&FtpCacheLock());
    }
    if (!snapshot.empty())
        FtpDiskCacheStore(site, key, snapshot.data(), (int)snapshot.size());
}

// 快照是否还缺 POSIX 元数据：wsl 第一段条目的 owner/group 为空（第二段 patch 后
// 才有真值）。同步枚举上屏后用它决定要不要起 meta-only 第二段——已有真值的
// 快照完全零开销。
inline BOOL FtpSnapshotNeedsPosix(const std::vector<FTPENTRY> &items)
{
    for (auto const &it : items)
        if (!it.szOwner[0]) return TRUE;
    return FALSE;
}

// 站点是不是 wsl 混合类型（两段式只对它生效，其余站点零开销）。
inline BOOL FtpSiteIsWsl(PCWSTR site)
{
    if (!site || !site[0]) return FALSE;
    const FTPSITE *s = FtpSiteFind(site);
    return s && 0 == _wcsicmp(s->type, L"wsl");
}

// 两段式的第二段主体：wsl.exe 批量 stat → patch 缓存（含磁盘落盘）。
// 失败重试（2026-10-03）：大目录的 WSLSTAT 是几十秒级的长操作，管道忙/瞬时失败
// 一次就永久丢 POSIX（视图不会自己再触发）——3 次尝试 + 退避，全败才放弃并记日志。
// 第二段是增量美化，绝不能因为它影响第一段已经上屏的内容。
inline void FtpWslSecondPhase(PCWSTR site, PCWSTR folder)
{
    if (!FtpSiteIsWsl(site)) return;
    for (int attempt = 1; attempt <= 3; ++attempt)
    {
        std::string text;
        if (!FtpBridgeWslStat(site, folder, text))
        {
            ProbeLog(L"[WSL] second phase failed site='%s' path='%s' attempt=%d",
                     site ? site : L"", folder ? folder : L"/", attempt);
            if (attempt < 3) Sleep(attempt == 1 ? 2000 : 5000);
            continue;
        }
        std::vector<FTPENTRY> posix;
        if (!FtpParseWslStat(text, posix) || posix.empty())
        {
            ProbeLog(L"[WSL] second phase empty site='%s' path='%s' attempt=%d",
                     site ? site : L"", folder ? folder : L"/", attempt);
            if (attempt < 3) Sleep(attempt == 1 ? 2000 : 5000);
            continue;
        }
        FtpCachePatchPosix(site, folder, posix);
        ProbeLog(L"[WSL] second phase patched site='%s' path='%s' n=%u attempt=%d",
                 site ? site : L"", folder ? folder : L"/", (UINT)posix.size(), attempt);
        return;
    }
}

// Cache entry age check. Entries are stamped with GetTickCount64() when they
// are STORED, which can be later than a `now` sampled earlier in the same call
// (a fetch sits between the two). `now - tick` in ULONGLONG then underflows to
// ~2^64, which is ">= TTL" for any TTL, so a just-stored entry looked expired:
// FtpListCachedAll() filled the cache and then reported a listing failure,
// which is why expanding a COLD folder into a data object produced one item
// (the folder itself) and pasting it created an empty directory.
// Compare SIGNED so a tick slightly in the future reads as age <= 0 (fresh).
inline BOOL FtpCacheFresh(ULONGLONG now, ULONGLONG tick, ULONGLONG ttlMs)
{
    return (LONGLONG)(now - tick) < (LONGLONG)ttlMs;
}

// Single-item lookup from the in-memory cache WITHOUT copying the whole
// listing. Large-directory performance: Explorer queries metadata for every
// item (icon, each Details cell, properties), so copying the full vector per
// query would be O(n) per query -> O(n^2) rendering. Returns TRUE on a hit;
// FALSE when the directory is not cached (caller populates then retries).
inline BOOL FtpCacheFindOne(PCWSTR site, PCWSTR folder, PCWSTR name, FTPENTRY *out)
{
    if (!site || !site[0] || !name || !name[0] || !out) return FALSE;
    PCWSTR key = (folder && folder[0]) ? folder : L"/";
    ULONGLONG now = GetTickCount64();
    AcquireSRWLockShared(&FtpCacheLock());
    for (auto const &e : FtpCacheEntries())
        if (0 == StrCmp(e.site, site) && 0 == StrCmp(e.path, key))
        {
            if (FtpCacheFresh(now, e.tick, FtpCacheTtlMs()))
                for (auto const &it : e.items)
                    if (0 == StrCmp(it.szName, name))
                    {
                        *out = it;
                        ReleaseSRWLockShared(&FtpCacheLock());
                        return TRUE;
                    }
            break;
        }
    ReleaseSRWLockShared(&FtpCacheLock());
    return FALSE;
}

// Pure in-memory cache peek (NO disk-cache fallback, NO network/pipe fetch).
// Returns TRUE and deep-copies the FULL listing if the directory is currently
// cached (within TTL, i.e. the in-memory contents are the real remote listing).
// Returns FALSE when the directory is not in memory — the caller must NOT then
// do a synchronous FtpListCachedAll on the shell UI thread (a cold 100k-dir
// listing is a ~5-9MB / multi-second pipe read that freezes Explorer, which is
// exactly what Explorer's delete pre-count and a large-dir navigation hit).
// Callers that get FALSE should enumerate EMPTY and let FtpPrefetchQuiet fill
// the cache asynchronously + SHChangeNotify refresh the view.
inline BOOL FtpCachePeekAll(PCWSTR site, PCWSTR path, std::vector<FTPENTRY> &out, ULONGLONG *ageMsOut = NULL)
{
    out.clear();
    if (ageMsOut) *ageMsOut = 0;
    if (!site || !site[0]) return FALSE;
    PCWSTR key = (path && path[0]) ? path : L"/";
    ULONGLONG now = GetTickCount64();
    AcquireSRWLockShared(&FtpCacheLock());
    for (auto const &entry : FtpCacheEntries())
    {
        if (0 == StrCmp(entry.path, key) && 0 == StrCmp(entry.site, site) && FtpCacheFresh(now, entry.tick, FtpCacheTtlMs()))
        {
            out = entry.items;
            if (ageMsOut) *ageMsOut = (now >= entry.tick) ? (now - entry.tick) : 0;
            ReleaseSRWLockShared(&FtpCacheLock());
            return TRUE;
        }
    }
    ReleaseSRWLockShared(&FtpCacheLock());
    return FALSE;
}

// ---------------------------------------------------------------------------
// UI-thread fetch suppression window.
//
// Explorer builds the *default* context menu (and through it the Delete /
// Properties command-bar verbs) by calling GetUIObjectOf(IID_IContextMenu) ->
// SHCreateDefaultContextMenu, which queries our attached IDataObject. That query
// reaches CRemoteDataObject::ExpandIfNeeded -> ExpandInto -> FtpListCachedAll,
// which on a COLD directory is a synchronous ~5-9MB / multi-second pipe read on
// the shell UI thread (log: "[BRIDGE] path=.../big-5 bytes=9188907
// elapsed=6875" fired inside the IContextMenu build). That is the "转圈圈很久"
// before the Delete / Properties / right-click UI appears.
//
// While this counter is > 0 the data object must NOT start a network/pipe fetch;
// it reads the cache only and lets the background prefetch warm it. Ctrl+C copy
// does NOT go through the context menu, so it is unaffected and keeps its full
// eager expansion (copy needs the complete file list).
inline volatile LONG *UiFetchSuppressCounter()
{
    static volatile LONG c = 0;
    return &c;
}
inline BOOL UiFetchSuppressed()
{
    return *UiFetchSuppressCounter() > 0;
}
struct UiFetchSuppressGuard
{
    UiFetchSuppressGuard() { InterlockedIncrement(UiFetchSuppressCounter()); }
    ~UiFetchSuppressGuard() { InterlockedDecrement(UiFetchSuppressCounter()); }
};

// Immediate view notify (background). The patched cache entry already exists,
// so the re-enumeration shows the change at once (no network involved).
inline void FtpNotifyUpdateDir(PIDLIST_ABSOLUTE notifyPidl)
{
    if (!notifyPidl) return;
    struct Runner
    {
        static DWORD WINAPI Run(LPVOID p)
        {
            SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_IDLIST, (PCIDLIST_ABSOLUTE)p, NULL);
            ILFree((PIDLIST_ABSOLUTE)p);
            DllRelease();
            return 0;
        }
    };
    DllAddRef();   // 2026-09-20: pin the module until the runner below returns
    HANDLE h = CreateThread(NULL, 0, Runner::Run, ILCloneFull(notifyPidl), 0, NULL);
    if (h) CloseHandle(h);
    else DllRelease();
}

// Background prefetch: replace the (possibly stale or empty) cache with the
// real listing (accurate metadata). Runs entirely off the caller's thread.
// When `notifyPidl` is non-NULL, fires SHCNE_UPDATEDIR after a successful fill
// so an empty view that was returned while the cache was cold repopulates as
// soon as the listing is ready (e.g. async enumeration of a big directory).
struct FtpPrefetchCtx
{
    WCHAR site[64];
    WCHAR folder[600];
    WCHAR key[700];                // "site|folder", removed from the in-flight set on exit
    PIDLIST_ABSOLUTE notifyPidl;   // cloned by FtpPrefetchQuiet, freed here
    BOOL fMetaOnly;                // TRUE = 条目已由同步枚举上屏入缓存，只补 wsl POSIX 元数据
};

// In-flight prefetch set: many cold GetItemMeta calls (per rendered item / per
// sort comparison / per Details cell) must not spawn one thread each.
inline SRWLOCK &FtpPrefetchLock()
{
    static SRWLOCK l = SRWLOCK_INIT;
    return l;
}
inline std::vector<std::wstring> &FtpPrefetchInFlight()
{
    static std::vector<std::wstring> v;
    return v;
}
inline BOOL FtpPrefetchBegin(PCWSTR key)
{
    AcquireSRWLockExclusive(&FtpPrefetchLock());
    std::vector<std::wstring> &v = FtpPrefetchInFlight();
    if (std::find(v.begin(), v.end(), key) != v.end())
    {
        ReleaseSRWLockExclusive(&FtpPrefetchLock());
        return FALSE;
    }
    v.push_back(key);
    ReleaseSRWLockExclusive(&FtpPrefetchLock());
    return TRUE;
}
// 只读查询：某个键的预取/预热是否正在跑。
inline BOOL FtpPrefetchInFlightHas(PCWSTR key)
{
    BOOL found = FALSE;
    AcquireSRWLockShared(&FtpPrefetchLock());
    std::vector<std::wstring> &v = FtpPrefetchInFlight();
    found = (std::find(v.begin(), v.end(), std::wstring(key)) != v.end());
    ReleaseSRWLockShared(&FtpPrefetchLock());
    return found;
}
inline void FtpPrefetchEnd(PCWSTR key)
{
    AcquireSRWLockExclusive(&FtpPrefetchLock());
    std::vector<std::wstring> &v = FtpPrefetchInFlight();
    v.erase(std::remove(v.begin(), v.end(), std::wstring(key)), v.end());
    ReleaseSRWLockExclusive(&FtpPrefetchLock());
}
// Pending UPDATEDIR notifications for keys that are ALREADY being prefetched.
// Race fixed 2026-09-20: mkdir/rename start a prefetch WITHOUT a notify PIDL;
// the view re-enumeration that follows calls FtpPrefetchQuiet WITH one, but the
// in-flight dedup used to drop it on the floor — the prefetch then completed
// silently and the view stayed on the "loading..." placeholder forever (mkdir
// showed nothing / the new directory looked empty). Late notifies are queued
// here and ALL fired when the in-flight fetch completes.
inline SRWLOCK &FtpPrefetchNotifyLock()
{
    static SRWLOCK l = SRWLOCK_INIT;
    return l;
}
struct FtpPrefetchNotify
{
    std::wstring key;
    PIDLIST_ABSOLUTE pidl;   // cloned, freed on fire
};
inline std::vector<FtpPrefetchNotify> &FtpPrefetchNotifyPending()
{
    static std::vector<FtpPrefetchNotify> v;
    return v;
}
inline void FtpPrefetchNotifyAdd(PCWSTR key, PIDLIST_ABSOLUTE pidl)
{
    if (!key || !key[0] || !pidl) return;
    PIDLIST_ABSOLUTE c = ILCloneFull(pidl);
    if (!c) return;
    AcquireSRWLockExclusive(&FtpPrefetchNotifyLock());
    auto &v = FtpPrefetchNotifyPending();
    int same = 0;
    for (auto &n : v) if (n.key == key && ++same >= 8) break;
    if (same >= 8)
    {
        // Bound the queue: stale views may pile up; drop the oldest for this key.
        for (auto it = v.begin(); it != v.end(); ++it)
            if (it->key == key) { ILFree(it->pidl); v.erase(it); break; }
    }
    FtpPrefetchNotify n; n.key = key; n.pidl = c;
    v.push_back(n);
    ReleaseSRWLockExclusive(&FtpPrefetchNotifyLock());
}
// Fire every pending notify for key. Caller holds no locks (SHChangeNotify out).
inline void FtpPrefetchNotifyFire(PCWSTR key)
{
    std::vector<PIDLIST_ABSOLUTE> fire;
    AcquireSRWLockExclusive(&FtpPrefetchNotifyLock());
    auto &v = FtpPrefetchNotifyPending();
    for (auto it = v.begin(); it != v.end();)
    {
        if (it->key == key) { fire.push_back(it->pidl); it = v.erase(it); }
        else ++it;
    }
    ReleaseSRWLockExclusive(&FtpPrefetchNotifyLock());
    for (auto p : fire)
    {
        SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_IDLIST, (PCIDLIST_ABSOLUTE)p, NULL);
        ILFree(p);
    }
}

static DWORD WINAPI FtpPrefetchThreadProc(LPVOID p)
{
    FtpPrefetchCtx *c = static_cast<FtpPrefetchCtx *>(p);
    // A stuck in-flight key makes every later enumeration return the loading
    // placeholder forever, so the key MUST be released on every exit path —
    // including a C++ exception escaping the listing below. catch(...) here
    // keeps the key set consistent; the view simply retries on next navigate.
    try
    {
        std::vector<FTPENTRY> warm;
        ULONGLONG pfStart = GetTickCount64();
        if (!c->fMetaOnly)
        {
            // 2026-09-21: 必须走强制刷新。之前调 FtpListCachedAll，磁盘快照命中
            // （24h 内）就直接返回、根本不碰网络——"静默预取修正元数据"的注释是假的。
            if (!FtpListForceRefresh(c->site, c->folder, warm))
            {
                // Transient bridge/network hiccup: the optimistic patch entries would
                // otherwise linger with guessed metadata. Retry once after a beat.
                Sleep(300);
                warm.clear();
                FtpListForceRefresh(c->site, c->folder, warm);
            }
            ProbeLog(L"[MUT] quiet prefetch site='%s' path='%s' n=%u", c->site, c->folder, (UINT)warm.size());
            // wsl 实时模式：全量预取的 LIST 耗时也参与"值得缓存"判定——大目录首次
            // 加载走的是预取路径（同步枚举 2.5s 就放弃了），它慢就该被缓存。
            if (FtpSiteIsWsl(c->site) && FtpWslCacheWorthyMs() > 0 &&
                GetTickCount64() - pfStart >= FtpWslCacheWorthyMs())
            {
                FtpWslMarkCacheWorthy(c->site, c->folder);
                ProbeLog(L"[MUT] wsl cache-worthy site='%s' path='%s' elapsed=%llums",
                         c->site, c->folder, GetTickCount64() - pfStart);
            }
        }
        else
        {
            // meta-only（2026-10-03）：条目已由同步枚举直接上屏并入缓存，这里不再
            // 重拉 LIST、也不发「内容先行」UPDATEDIR —— 只补 POSIX 元数据。
            ProbeLog(L"[MUT] meta-only second phase site='%s' path='%s'", c->site, c->folder);
        }
        // ── wsl 混合站点（C1 两段式）── 非 metaOnly 时 ForceRefresh 存进缓存的
        // 是"第一段"（\\wsl$ 内容，POSIX 列为空/猜测值）：先发一次 UPDATEDIR 让
        // 内容立即上屏，再用 wsl.exe 批量 stat 补 POSIX 元数据并 patch 缓存；
        // 线程尾部原有的 UPDATEDIR 随后把列刷成真值。metaOnly 时内容已在屏上，
        // 直接进入第二段。非 wsl 站点这两步都是零开销空操作。
        if (FtpSiteIsWsl(c->site))
        {
            if (!c->fMetaOnly && c->notifyPidl)
                SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_IDLIST, c->notifyPidl, NULL);   // 内容先行
            FtpWslSecondPhase(c->site, c->folder);
        }
    }
    catch (...)
    {
        ProbeLog(L"[MUT] quiet prefetch threw site='%s' path='%s'", c->site, c->folder);
    }
    // Notify even when the fetch failed: the view re-enumerates (cold again ->
    // a fresh prefetch) instead of sitting on a stale placeholder.
    if (c->notifyPidl)
    {
        SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_IDLIST, c->notifyPidl, NULL);
        ILFree(c->notifyPidl);
    }
    FtpPrefetchNotifyFire(c->key);
    FtpPrefetchEnd(c->key);
    delete c;
    DllRelease();
    return 0;
}
inline void FtpPrefetchQuiet(PCWSTR site, PCWSTR folder, PIDLIST_ABSOLUTE notifyPidl = NULL, BOOL fMetaOnly = FALSE)
{
    if (!site || !site[0]) return;
    PCWSTR dir = (folder && folder[0]) ? folder : L"/";
    WCHAR key[700] = {};
    StringCchPrintf(key, ARRAYSIZE(key), L"%s|%s", site, dir);
    if (!FtpPrefetchBegin(key)) { FtpPrefetchNotifyAdd(key, notifyPidl); return; }  // already being fetched
    FtpPrefetchCtx *c = new (std::nothrow) FtpPrefetchCtx{};
    if (!c) { FtpPrefetchEnd(key); return; }
    StringCchCopy(c->site, ARRAYSIZE(c->site), site);
    StringCchCopy(c->folder, ARRAYSIZE(c->folder), dir);
    StringCchCopy(c->key, ARRAYSIZE(c->key), key);
    c->notifyPidl = notifyPidl ? ILCloneFull(notifyPidl) : NULL;
    c->fMetaOnly = fMetaOnly;
    DllAddRef();
    HANDLE h = CreateThread(NULL, 0, FtpPrefetchThreadProc, c, 0, NULL);
    if (h) CloseHandle(h);
    else
    {
        DllRelease();
        if (c->notifyPidl) ILFree(c->notifyPidl);
        FtpPrefetchEnd(key);
        delete c;
    }
}

// ---- 递归后台预热（2026-09-20：源端复制冻结取证后的缓解） ---------------------
// 复制一个远程目录时，Shell 在**发起窗口的 UI 线程**上查询 CFSTR_FILEDESCRIPTORW，
// 我们必须在返回前枚举整棵树；冷目录每多一个就多一次同步桥接 LIST。实测一个
// 26535 项的**扁平**目录，一次 LIST 就占住 UI 线程 2750 ms（探针：
// `[DATAOBJ] expand done cacheOnly=0 ... elapsedMs=2750`）。
// 这里在数据对象刚建立（Ctrl+C / 拖拽开始 / 菜单探测）时，就把子树在后台逐个列进
// 内存+磁盘缓存，等真正粘贴时展开基本全命中，不再在 UI 线程上等网络。
struct FtpWarmTreeCtx
{
    WCHAR site[64];
    WCHAR folder[600];
    WCHAR key[760];          // "tree|site|folder"，与普通预取共用去重表
    int maxDirs;
    int maxEntries;
};

static DWORD WINAPI FtpWarmTreeThreadProc(LPVOID p)
{
    FtpWarmTreeCtx *c = static_cast<FtpWarmTreeCtx *>(p);
    int dirs = 0, entries = 0;
    try
    {
        std::vector<std::wstring> queue;
        queue.push_back(c->folder);
        for (size_t qi = 0; qi < queue.size() && dirs < c->maxDirs; ++qi)
        {
            std::vector<FTPENTRY> kids;
            // 失败（网络/管道）就跳过这一棵，绝不影响别的目录。
            if (!FtpListCachedAll(c->site, queue[qi].c_str(), kids)) continue;
            ++dirs;
            entries += (int)kids.size();
            if (entries >= c->maxEntries) break;
            for (auto const &k : kids)
            {
                if (!k.fIsFolder || k.fIsSymlink) continue;   // 符号链接目录不跟随
                std::wstring child = queue[qi];
                if (child.empty() || child[child.size() - 1] != L'/') child += L'/';
                child += k.szName;
                queue.push_back(child);
            }
        }
        ProbeLog(L"[WARM] tree site='%s' root='%s' dirs=%d entries=%d", c->site, c->folder, dirs, entries);
    }
    catch (...)
    {
        ProbeLog(L"[WARM] tree threw site='%s' root='%s'", c->site, c->folder);
    }
    FtpPrefetchEnd(c->key);
    delete c;
    DllRelease();
    return 0;
}

// 后台递归把 `folder` 子树列进缓存。重复调用同一个子树会被去重表挡掉。
inline void FtpPrefetchTreeQuiet(PCWSTR site, PCWSTR folder, int maxDirs = 512, int maxEntries = 300000)
{
    if (!site || !site[0]) return;
    PCWSTR dir = (folder && folder[0]) ? folder : L"/";
    WCHAR key[760] = {};
    StringCchPrintf(key, ARRAYSIZE(key), L"tree|%s|%s", site, dir);
    if (!FtpPrefetchBegin(key)) return;                 // 已在预热这棵树
    FtpWarmTreeCtx *c = new (std::nothrow) FtpWarmTreeCtx{};
    if (!c) { FtpPrefetchEnd(key); return; }
    StringCchCopy(c->site, ARRAYSIZE(c->site), site);
    StringCchCopy(c->folder, ARRAYSIZE(c->folder), dir);
    StringCchCopy(c->key, ARRAYSIZE(c->key), key);
    c->maxDirs = maxDirs; c->maxEntries = maxEntries;
    DllAddRef();   // 2026-09-20: 线程自己 pin 模块
    HANDLE h = CreateThread(NULL, 0, FtpWarmTreeThreadProc, c, 0, NULL);
    if (h) CloseHandle(h);
    else { DllRelease(); FtpPrefetchEnd(key); delete c; }
}

// Returns count of cached entries for site+path (0 = miss/expired).
inline int FtpCacheLookup(PCWSTR site, PCWSTR path, FTPENTRY *out, int maxOut)
{
    if (maxOut <= 0) return 0; PCWSTR key = (path && path[0]) ? path : L"/"; ULONGLONG now = GetTickCount64(); int got = 0;
    AcquireSRWLockShared(&FtpCacheLock());
    for (auto &e : FtpCacheEntries()) if (0 == StrCmp(e.path, key) && 0 == StrCmp(e.site, site)) { if (FtpCacheFresh(now, e.tick, FtpCacheTtlMs())) { got = (int)e.items.size(); if (got > maxOut) got = maxOut; for (int i = 0; i < got; ++i) out[i] = e.items[i]; } break; }
    ReleaseSRWLockShared(&FtpCacheLock()); if (got) return got;
    std::vector<FTPENTRY> disk; if (!FtpDiskCacheLoad(site, key, disk, FtpCacheDiskMaxAgeMs())) return 0; got = (int)disk.size(); if (got > maxOut) got = maxOut; for (int i = 0; i < got; ++i) out[i] = disk[i]; return got;
}

inline void FtpCacheStore(PCWSTR site, PCWSTR path, const FTPENTRY *items, int count)
{
    if (!site || !site[0] || count < 0) return; PCWSTR key = (path && path[0]) ? path : L"/"; ULONGLONG now = GetTickCount64();
    AcquireSRWLockExclusive(&FtpCacheLock()); auto &v = FtpCacheEntries();
    for (auto it = v.begin(); it != v.end();) { if (0 == StrCmp(it->path, key) && 0 == StrCmp(it->site, site)) it = v.erase(it); else ++it; }
    FtpCacheEntry e = {}; StringCchCopy(e.site, ARRAYSIZE(e.site), site); StringCchCopy(e.path, ARRAYSIZE(e.path), key); e.tick = now; for (int i = 0; i < count; ++i) e.items.push_back(items[i]); v.push_back(std::move(e));
    for (auto it = v.begin(); it != v.end();) { if (!FtpCacheFresh(now, it->tick, FtpCacheTtlMs())) it = v.erase(it); else ++it; } while (v.size() > FTP_CACHE_MAX_DIRS) v.erase(v.begin()); ReleaseSRWLockExclusive(&FtpCacheLock());
    FtpDiskCacheStore(site, key, items, count);
}

// 把"刚从磁盘快照读回来"的内容提升进内存缓存。磁盘命中回填是必须的：
// 以前 FtpListCachedAll 命中磁盘后直接 return，内存仍然是冷的，于是紧接着的
// EnumObjects（只读内存）又 miss，视图永远热不起来。
// 不落盘 —— 内容本来就是从磁盘读出来的。
inline void FtpCachePromote(PCWSTR site, PCWSTR path, const std::vector<FTPENTRY> &items)
{
    if (!site || !site[0] || items.empty()) return;
    PCWSTR key = (path && path[0]) ? path : L"/";
    ULONGLONG now = GetTickCount64();
    AcquireSRWLockExclusive(&FtpCacheLock()); auto &v = FtpCacheEntries();
    for (auto it = v.begin(); it != v.end();) { if (0 == StrCmp(it->path, key) && 0 == StrCmp(it->site, site)) it = v.erase(it); else ++it; }
    FtpCacheEntry e = {}; StringCchCopy(e.site, ARRAYSIZE(e.site), site); StringCchCopy(e.path, ARRAYSIZE(e.path), key); e.tick = now; e.items = items; v.push_back(std::move(e));
    for (auto it = v.begin(); it != v.end();) { if (!FtpCacheFresh(now, it->tick, FtpCacheTtlMs())) it = v.erase(it); else ++it; } while (v.size() > FTP_CACHE_MAX_DIRS) v.erase(v.begin());
    ReleaseSRWLockExclusive(&FtpCacheLock());
}

// 解析桥接/CLI 的 "ITEM\t..." 文本（FtpListCached 与 FtpListForceRefresh 共用，
// 保证"缓存读"和"强制刷新"看到完全一致的数据；与旧 FtpListCached 内联解析逐行一致）。
inline BOOL FtpParseBridgeItems(PCWSTR site, PCWSTR path, const std::string &text, std::vector<FTPENTRY> &listed)
{
    listed.clear();
    size_t pos = 0;
    while (pos < text.size())
    {
        size_t end = text.find('\n', pos); if (end == std::string::npos) end = text.size();
        std::string line = text.substr(pos, end - pos); pos = end + 1;
        if (!line.empty() && line.back() == '\r') line.pop_back();
        if (line.rfind("ITEM\t", 0) != 0) continue;
        WCHAR wide[2048];
        if (!MultiByteToWideChar(CP_UTF8, 0, line.c_str(), -1, wide, ARRAYSIZE(wide))) continue;
        // Manual split that KEEPS empty fields. wcstok_s would skip consecutive
        // tabs (e.g. SFTP rows have empty owner/group => "\t\t"), shifting every
        // field index and corrupting the name/uid/gid columns.
        WCHAR *fields[14] = {}; int nf = 0;
        WCHAR *p = wide;
        while (nf < 14)
        {
            WCHAR *tab = wcschr(p, L'\t');
            if (tab) *tab = 0;
            fields[nf++] = p;
            if (!tab) break;
            p = tab + 1;
        }
        if (nf < 10) continue;
        FTPENTRY &item = listed.emplace_back();
        DWORD mode = 0;
        if (fields[1]) { for (int i = 0; i < 9; i++) { if (fields[1][i + 1] != L'-') mode |= (0400 >> i); } }
        item.dwMode  = mode;
        item.dwMtime = (DWORD)_wtoi64(fields[2]);
        item.dwSize  = _wcstoui64(fields[3], NULL, 10);
        StringCchCopy(item.szOwner, ARRAYSIZE(item.szOwner), fields[4]);
        StringCchCopy(item.szGroup, ARRAYSIZE(item.szGroup), fields[5]);
        item.fIsFolder  = _wtoi(fields[6]) != 0;
        item.fIsSymlink = _wtoi(fields[7]) != 0;
        item.dwUid = (nf > 10 && fields[10] && fields[10][0]) ? (DWORD)_wtoi64(fields[10]) : 0xFFFFFFFF;
        item.dwGid = (nf > 11 && fields[11] && fields[11][0]) ? (DWORD)_wtoi64(fields[11]) : 0xFFFFFFFF;
        // 第 13 列（可缺）：服务器时区偏移，-1 = 未探测。老服务只给 12 列，按未探测处理。
        item.serverOffsetMinutes = (nf > 12 && fields[12] && fields[12][0]) ? _wtoi(fields[12]) : -1;
        // 第 14 列（可缺）：符号链接的目标类型没判定出来（跟随 STAT 超预算）。
        // 这一位只影响**双击行为**：不下载，先问用户要不要继续解析。老服务没有这列 → 0。
        item.fUnresolved = (nf > 13 && fields[13] && fields[13][0]) ? (_wtoi(fields[13]) != 0) : FALSE;
        StringCchCopy(item.szName, ARRAYSIZE(item.szName), fields[9]);
    }
    if (text.rfind("FAIL:", 0) == 0) return FALSE;
    // Health probe (2026-09-06): a listing where nearly every item has
    // mtime==0 AND size==0 AND no owner is almost certainly a corrupt
    // response/parse — it would blank all columns and scramble sorting
    // (folders no longer first) until the 3s TTL expires. Log any such
    // batch so the intermittent blank-columns report can be pinned.
    if (!listed.empty())
    {
        int zeroed = 0;
        for (auto const &it : listed)
            if (it.dwMtime == 0 && it.dwSize == 0 && !it.fIsFolder && !it.szOwner[0]) zeroed++;
        if (zeroed * 2 >= (int)listed.size())
            ProbeLog(L"[HEALTH] suspicious listing site='%s' path='%s' n=%u zeroed=%u",
                     site, path, (UINT)listed.size(), (UINT)zeroed);
    }
    return TRUE;
}

// 起一次一次性 CLI（常驻服务没跑时的兜底），把它的 stdout+stderr 读进 text。
// verbArgs 形如 L"pipe \"WSL\" \"/\"" —— LIST 与 STAT 共用，免得再养一份进程管道代码。
inline BOOL FtpRunCliToText(PCWSTR verbArgs, std::string &text)
{
    WCHAR cmd[1400];
    StringCchPrintf(cmd, ARRAYSIZE(cmd), L"\"%s\" %s", GetCliPath(), verbArgs);
    SECURITY_ATTRIBUTES sa = { sizeof(sa), NULL, TRUE };
    HANDLE rd = NULL, wr = NULL;
    if (!CreatePipe(&rd, &wr, &sa, 0)) return FALSE;
    SetHandleInformation(rd, HANDLE_FLAG_INHERIT, 0);
    STARTUPINFOW si = { sizeof(si) };
    si.dwFlags = STARTF_USESTDHANDLES;
    si.hStdOutput = wr; si.hStdError = wr; si.hStdInput = GetStdHandle(STD_INPUT_HANDLE);
    PROCESS_INFORMATION pi = {};
    BOOL spawned = CreateProcessW(NULL, cmd, NULL, NULL, TRUE, CREATE_NO_WINDOW, NULL, NULL, &si, &pi);
    CloseHandle(wr);
    if (!spawned) { CloseHandle(rd); return FALSE; }
    char buf[4096]; DWORD got = 0;
    while (ReadFile(rd, buf, sizeof(buf), &got, NULL) && got) text.append(buf, got);
    CloseHandle(rd);
    WaitForSingleObject(pi.hProcess, 8000);
    CloseHandle(pi.hThread); CloseHandle(pi.hProcess);
    return TRUE;
}

// 真正走一次网络：先常驻桥接，失败再起一次 CLI 子进程（与旧 FtpListCached 一致）。
inline BOOL FtpFetchLiveListing(PCWSTR site, PCWSTR path, std::vector<FTPENTRY> &listed)
{
    listed.clear();
    PCWSTR pszPath = (path && path[0]) ? path : L"/";
    std::string text;
    if (!FtpBridgeList(site, pszPath, text))
    {
        WCHAR args[1300];
        StringCchPrintf(args, ARRAYSIZE(args), L"pipe \"%s\" \"%s\"", site, pszPath);
        if (!FtpRunCliToText(args, text)) return FALSE;
    }
    return FtpParseBridgeItems(site, pszPath, text, listed);
}

// 只问"这一个路径自己是什么"，不列它的父目录。命中则填 out 返回 TRUE。
// 地址栏直达深层路径时必需：祖先可以是"可穿越不可列"的（/mnt/sdb1 这类 711），
// 逐段列父目录会在第一个这样的祖先上失败，而目标本身完全可访问 —— WinSCP 就是直接
// stat 全路径，从不要求祖先可读。桥接不在时退化成一次 CLI stat（同格式）。
inline BOOL FtpStatProbe(PCWSTR site, PCWSTR fullPath, FTPENTRY *out)
{
    // 这条走的是 shell 的解析路径（ParseDisplayName），必须便宜且有界：
    //   * 不起 CLI 子进程（一次 CLI = 一次全新登录，秒级，正是"每个目录转 3 秒"的量级）；
    //   * 每个进程 30 秒内最多问 12 次 —— 问不到就退回原来的"报找不到"，
    //     因为这只该在"父目录确实不可列"的地址栏直达场景里兜一次底。
    // 读超时 5s（原 1.2s）：这是**用户在地址栏敲路径**的场景——一次一条、值得等。
    // 实测远程站点冷会话（SSH 握手 2-5s）或服务端 STAT 排在慢 LIST 后面（_providerGate）
    // 都会吃满 1.2s，兜底等于虚设（用户实测 /mnt/sdb1 711 直达仍报 0x80070002）。
    static volatile LONG s_budget = 0;
    static volatile ULONGLONG s_window = 0;
    ULONGLONG now = GetTickCount64();
    if (now - s_window > 30000) { s_window = now; s_budget = 0; }
    if (InterlockedIncrement(&s_budget) > 12)
    {
        ProbeLog(L"[STAT] 限流跳过 site='%s' path='%s'（30 秒内已问过 12 次）", site, fullPath);
        return FALSE;
    }
    std::string text;
    if (!FtpBridgeStat(site, fullPath, text, 5000))
    {
        ProbeLog(L"[STAT] 桥接 stat 失败或超时 site='%s' path='%s'", site ? site : L"", fullPath ? fullPath : L"/");
        return FALSE;
    }
    std::vector<FTPENTRY> items;
    if (!FtpParseBridgeItems(site, fullPath, text, items) || items.empty()) return FALSE;
    if (out) *out = items.front();
    return TRUE;
}


// 强制刷新（2026-09-21）：绕过内存+磁盘快照，直接拉一次服务器 LIST 并替换缓存键。
// 给"后台预取 / 解析未命中重试 / 超龄重验"用。之前 FtpPrefetchQuiet 调的是
// FtpListCachedAll——内存 5 分钟、磁盘 24 小时内命中就直接返回、根本不碰网络，
// 所谓"刷新"等于只刷了 UI，这正是"远程目录不是实时 + F5 无效"的根因。
inline BOOL FtpListForceRefresh(PCWSTR site, PCWSTR path, std::vector<FTPENTRY> &out)
{
    out.clear();
    PCWSTR key = (path && path[0]) ? path : L"/";
    std::vector<FTPENTRY> listed;
    if (!FtpFetchLiveListing(site, key, listed)) return FALSE;
    FtpCacheStore(site, key, listed.data(), (int)listed.size());
    out = listed;
    ProbeLog(L"[REFRESH] forced live site='%s' path='%s' n=%u", site, key, (UINT)out.size());
    return TRUE;
}

// wsl 同步枚举专用（无占位符方案，2026-10-03）：只走桥接 + 短超时，成功即入缓存。
// 失败不做 CLI 兜底 —— 同步路径的时间预算只有"目录打开的一瞬"，发行版冷启动这类
// 慢场景由调用方回退占位符路径，交给后台预取慢慢来。
inline BOOL FtpListForceRefreshBounded(PCWSTR site, PCWSTR path, std::vector<FTPENTRY> &out, ULONGLONG bridgeTimeoutMs)
{
    out.clear();
    PCWSTR key = (path && path[0]) ? path : L"/";
    std::string text;
    if (!FtpBridgeList(site, key, text, bridgeTimeoutMs)) return FALSE;
    if (!FtpParseBridgeItems(site, key, text, out)) return FALSE;
    FtpCacheStore(site, key, out.data(), (int)out.size());
    ProbeLog(L"[REFRESH] wsl sync-list site='%s' path='%s' n=%u", site, key, (UINT)out.size());
    return TRUE;
}

// Spawn the CLI bridge once per site+path per TTL, parse tab-separated items,
// cache the result. Returns item count (0 on failure).
inline int FtpListCached(PCWSTR site, PCWSTR path, FTPENTRY *out, int maxItems)
{
    int cached = FtpCacheLookup(site, path, out, maxItems);
    if (cached > 0) return cached;

    PCWSTR pszPath = (path && path[0]) ? path : L"/";
    std::vector<FTPENTRY> listed;
    if (!FtpFetchLiveListing(site, pszPath, listed)) return 0;
    // Cache the complete remote listing. The caller may ask for only a slice,
    // but a later Explorer enumeration must not inherit that artificial cap.
    FtpCacheStore(site, pszPath, listed.data(), (int)listed.size());
    int n = (int)listed.size();
    if (n > maxItems) n = maxItems;
    for (int i = 0; i < n; i++) out[i] = listed[i];
    return n;
}

// ── 最近目录（MRU）并行静默重验（2026-09-21）──────────────────────────────
// 记录最近打开的目录；后台定期（默认 120 秒）并行拉取新状态：
//   * 没变 → 只把内存/磁盘 tick 拨到现在（续期），不碰 UI；
//   * 变了 → 替换缓存并通知视图重枚举。
// 开关与参数全部可设置（MruRevalidate / MruIntervalSeconds / MruMaxDirs）。
struct FtpMruEntry
{
    std::wstring site;
    std::wstring folder;
    PIDLIST_ABSOLUTE pidl;      // 上次看到该目录的视图（clone，淘汰时释放）
    ULONGLONG lastCheck;        // 上次重验（tick ms）
};
inline std::vector<FtpMruEntry> &FtpMruList()
{
    static std::vector<FtpMruEntry> v;
    return v;
}
inline SRWLOCK &FtpMruLock()
{
    static SRWLOCK l = SRWLOCK_INIT;
    return l;
}
inline ULONGLONG FtpMruIntervalMs()
{
    static ULONGLONG s_v = 0, s_t = 0;
    ULONGLONG now = GetTickCount64();
    if (!s_v || now - s_t > 30000) { s_v = ErfRegDwordClamped(L"MruIntervalSeconds", 120, 30, 3600) * 1000ULL; s_t = now; }
    return s_v;
}
inline int FtpMruMaxDirs()
{
    static int s_v = 0; static ULONGLONG s_t = 0;
    ULONGLONG now = GetTickCount64();
    if (!s_v || now - s_t > 30000) { s_v = (int)ErfRegDwordClamped(L"MruMaxDirs", 8, 1, 32); s_t = now; }
    return s_v;
}
inline BOOL FtpMruEnabled()
{
    static LONG s_v = -1; static ULONGLONG s_t = 0;
    ULONGLONG now = GetTickCount64();
    if (s_v < 0 || now - s_t > 30000) { s_v = (LONG)ErfRegDword(L"MruRevalidate", 1); s_t = now; }
    return s_v != 0;
}
inline BOOL ErfMruHostAllowed()
{
    return ErfHostIsExplorer() || ErfHostIsOwnTool();
}
inline void FtpMruTouch(PCWSTR site, PCWSTR folder, PIDLIST_ABSOLUTE pidl)
{
    if (!FtpMruEnabled() || !ErfMruHostAllowed() || !site || !site[0]) return;
    std::wstring f = (folder && folder[0]) ? folder : L"/";
    AcquireSRWLockExclusive(&FtpMruLock());
    auto &v = FtpMruList();
    for (size_t i = 0; i < v.size(); ++i)
        if (v[i].site == site && v[i].folder == f)
        {
            FtpMruEntry e = std::move(v[i]);
            v.erase(v.begin() + i);
            if (e.pidl) ILFree(e.pidl);
            e.pidl = pidl ? ILCloneFull(pidl) : NULL;
            v.insert(v.begin(), std::move(e));
            ReleaseSRWLockExclusive(&FtpMruLock());
            return;
        }
    FtpMruEntry e;
    e.site = site; e.folder = f;
    e.pidl = pidl ? ILCloneFull(pidl) : NULL;
    e.lastCheck = GetTickCount64();   // 刚看过：下一轮到点再查，不重复拉
    v.insert(v.begin(), std::move(e));
    int maxDirs = FtpMruMaxDirs();
    while ((int)v.size() > maxDirs) { if (v.back().pidl) ILFree(v.back().pidl); v.pop_back(); }
    ReleaseSRWLockExclusive(&FtpMruLock());
}
// 顺序无关的比较：两次服务器 LIST 的顺序可能不一样。
inline BOOL FtpCachePeekAllOrDisk(PCWSTR site, PCWSTR path, std::vector<FTPENTRY> &out, ULONGLONG *ageMsOut);   // fwd (defined below)
inline BOOL FtpListingsEqual(const std::vector<FTPENTRY> &a, const std::vector<FTPENTRY> &b)
{
    if (a.size() != b.size()) return FALSE;
    std::vector<FTPENTRY> sa = a, sb = b;
    auto byName = [](const FTPENTRY &x, const FTPENTRY &y) { return StrCmp(x.szName, y.szName) < 0; };
    std::sort(sa.begin(), sa.end(), byName);
    std::sort(sb.begin(), sb.end(), byName);
    for (size_t i = 0; i < sa.size(); ++i)
    {
        const FTPENTRY &x = sa[i], &y = sb[i];
        if (StrCmp(x.szName, y.szName) != 0 || x.fIsFolder != y.fIsFolder ||
            x.dwSize != y.dwSize || x.dwMtime != y.dwMtime || x.dwMode != y.dwMode ||
            // 未解析位也算"内容变了"：后台解析成功后服务会把 0/1 翻转，
            // 不比较它的话视图会认为"没变化"而一直显示成文件。
            x.fUnresolved != y.fUnresolved)
            return FALSE;
    }
    return TRUE;
}
// 只续期：内容没变时把内存 tick 与磁盘 tick 都拨到现在，不通知视图。
inline void FtpCacheTouch(PCWSTR site, PCWSTR path)
{
    PCWSTR key = (path && path[0]) ? path : L"/";
    ULONGLONG now = GetTickCount64();
    AcquireSRWLockExclusive(&FtpCacheLock());
    for (auto &e : FtpCacheEntries())
        if (0 == StrCmp(e.path, key) && 0 == StrCmp(e.site, site)) { e.tick = now; break; }
    ReleaseSRWLockExclusive(&FtpCacheLock());
    sqlite3 *db = FtpDb();
    if (db)
    {
        FILETIME ft = {}; GetSystemTimeAsFileTime(&ft);
        ULARGE_INTEGER ftnow = {}; ftnow.LowPart = ft.dwLowDateTime; ftnow.HighPart = ft.dwHighDateTime;
        sqlite3_stmt *st = NULL;
        if (sqlite3_prepare_v2(db, "UPDATE dir_cache SET tick=?1 WHERE site=?2 AND path=?3", -1, &st, NULL) == SQLITE_OK)
        {
            std::string sSite = FtpUtf8(site ? site : L"");
            std::string sPath = FtpUtf8(key);
            sqlite3_bind_int64(st, 1, (sqlite3_int64)ftnow.QuadPart);
            sqlite3_bind_text(st, 2, sSite.c_str(), (int)sSite.size(), SQLITE_STATIC);
            sqlite3_bind_text(st, 3, sPath.c_str(), (int)sPath.size(), SQLITE_STATIC);
            sqlite3_step(st);
            sqlite3_finalize(st);
        }
    }
}
struct FtpMruJob
{
    std::wstring site;
    std::wstring folder;
    PIDLIST_ABSOLUTE pidl;
};
struct FtpMruPass
{
    std::vector<FtpMruJob> jobs;   // 本线程分到的
    volatile LONG *running;        // 全部线程共享：整个 pass 的锁
    volatile LONG *left;           // 剩余线程数；归零的线程负责解锁
};
static DWORD WINAPI FtpMruWorkerProc(LPVOID p)
{
    FtpMruPass *pass = static_cast<FtpMruPass *>(p);
    // 先把共享计数器取出来：delete pass 之后绝不能再碰它（use-after-free 会崩）。
    volatile LONG *running = pass->running;
    volatile LONG *left = pass->left;
    ULONGLONG now = GetTickCount64();
    for (auto &j : pass->jobs)
    {
        std::vector<FTPENTRY> live;
        if (!FtpFetchLiveListing(j.site.c_str(), j.folder.c_str(), live))
        {
            ProbeLog(L"[MRU] fetch failed site='%s' path='%s'", j.site.c_str(), j.folder.c_str());
        }
        else
        {
            std::vector<FTPENTRY> cur;
            if (!FtpCachePeekAllOrDisk(j.site.c_str(), j.folder.c_str(), cur, NULL) || cur.empty())
            {
                FtpCacheStore(j.site.c_str(), j.folder.c_str(), live.data(), (int)live.size());
                ProbeLog(L"[MRU] no cache, stored site='%s' path='%s' n=%u", j.site.c_str(), j.folder.c_str(), (UINT)live.size());
            }
            else if (FtpListingsEqual(cur, live))
            {
                FtpCacheTouch(j.site.c_str(), j.folder.c_str());
                ProbeLog(L"[MRU] unchanged site='%s' path='%s' n=%u (expiry extended)", j.site.c_str(), j.folder.c_str(), (UINT)live.size());
            }
            else
            {
                FtpCacheStore(j.site.c_str(), j.folder.c_str(), live.data(), (int)live.size());
                ProbeLog(L"[MRU] changed site='%s' path='%s' %u -> %u, notifying", j.site.c_str(), j.folder.c_str(), (UINT)cur.size(), (UINT)live.size());
                if (j.pidl) SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_IDLIST, (PCIDLIST_ABSOLUTE)j.pidl, NULL);
            }
        }
        if (j.pidl) ILFree(j.pidl);
        AcquireSRWLockExclusive(&FtpMruLock());
        for (auto &e : FtpMruList())
            if (e.site == j.site && e.folder == j.folder) { e.lastCheck = now; break; }
        ReleaseSRWLockExclusive(&FtpMruLock());
    }
    delete pass;
    DllRelease();
    if (InterlockedDecrement(left) == 0)
        InterlockedExchange(running, 0);
    return 0;
}
// 到点就扫一轮 MRU（最多 3 路并行）。调一次只做两次静态判断，开销可忽略，
// 所以 EnumObjects 里每次枚举都可以调。
inline void FtpMruPassIfDue()
{
    if (!FtpMruEnabled() || !ErfMruHostAllowed()) return;
    static ULONGLONG s_lastPass = 0;
    static volatile LONG s_running = 0;
    static volatile LONG s_left = 0;
    ULONGLONG now = GetTickCount64();
    ULONGLONG interval = FtpMruIntervalMs();
    if (now - s_lastPass < interval) return;
    if (InterlockedCompareExchange(const_cast<LONG *>(&s_running), 1, 0) != 0) return;
    s_lastPass = now;
    std::vector<FtpMruJob> due;
    int maxDirs = 0;
    AcquireSRWLockShared(&FtpMruLock());
    maxDirs = FtpMruMaxDirs();
    for (auto &e : FtpMruList())
    {
        if ((int)due.size() >= maxDirs) break;
        if (now - e.lastCheck < interval) continue;
        FtpMruJob j; j.site = e.site; j.folder = e.folder;
        j.pidl = e.pidl ? ILCloneFull(e.pidl) : NULL;
        due.push_back(std::move(j));
    }
    ReleaseSRWLockShared(&FtpMruLock());
    if (due.empty()) { InterlockedExchange(const_cast<LONG *>(&s_running), 0); return; }
    const int lanes = (int)due.size() < 3 ? (int)due.size() : 3;
    s_left = lanes;
    size_t at = 0;
    for (int k = 0; k < lanes; ++k)
    {
        FtpMruPass *pass = new (std::nothrow) FtpMruPass{};
        if (!pass) continue;
        pass->running = &s_running;
        pass->left = &s_left;
        size_t n = (due.size() - at) / (size_t)(lanes - k);
        for (size_t i = 0; i < n && at < due.size(); ++i, ++at)
            pass->jobs.push_back(std::move(due[at]));
        DllAddRef();
        HANDLE h = CreateThread(NULL, 0, FtpMruWorkerProc, pass, 0, NULL);
        if (h) CloseHandle(h);
        else
        {
            // 起线程失败是极小概率事件，但不能让 s_running 卡死（否则 MRU 永久停摆），
            // 也不能漏掉已 clone 的 pidl。
            DllRelease();
            for (auto &j : pass->jobs) if (j.pidl) ILFree(j.pidl);
            delete pass;
            if (InterlockedDecrement(const_cast<LONG *>(&s_left)) == 0)
                InterlockedExchange(const_cast<LONG *>(&s_running), 0);
        }
    }
}

// Returns the complete cached listing. On a miss, populate the cache once via
// FtpListCached, which now parses the full CLI output before copying a slice.
inline BOOL FtpListCachedAll(PCWSTR site, PCWSTR path, std::vector<FTPENTRY> &out, bool waitForWarm)
{
    out.clear();
    PCWSTR key = (path && path[0]) ? path : L"/";
    ULONGLONG now = GetTickCount64();
    AcquireSRWLockShared(&FtpCacheLock());
    for (auto const &entry : FtpCacheEntries())
    {
        if (0 == StrCmp(entry.path, key) && 0 == StrCmp(entry.site, site) && FtpCacheFresh(now, entry.tick, FtpCacheTtlMs()))
        {
            out = entry.items;
            ReleaseSRWLockShared(&FtpCacheLock());
            return TRUE;
        }
    }
    ReleaseSRWLockShared(&FtpCacheLock());

    // 磁盘快照命中：立刻用它（"关掉资源管理器窗口再打开还是热目录"就是从这儿来的），
    // 并提升进内存，让紧接着的 EnumObjects（只读内存）也能命中。
    if (FtpDiskCacheLoad(site, key, out, FtpCacheDiskMaxAgeMs()))
    {
        FtpCachePromote(site, key, out);
        return TRUE;
    }

    // 同一个目录的**后台预热**（tree|site|dir）正在跑时，先等它把内存缓存填好，
    // 而不是再发一次同步网络 LIST。实测同一次数据对象展开里"预热 + 同步 LIST"
    // 会各拉一遍（扁平 4469 项目录：预热 ~0.5 s，同步 LIST 占住 UI 线程 2.6 s）。
    // waitForWarm 只由数据对象展开路径传入 —— 预热线程自身调用时必须为 false，
    // 否则会等自己（那个键就是它持有的）。
    if (waitForWarm)
    {
        WCHAR warmKey[760] = {};
        StringCchPrintf(warmKey, ARRAYSIZE(warmKey), L"tree|%s|%s", site, key);
        if (FtpPrefetchInFlightHas(warmKey))
        {
            const ULONGLONG deadline = GetTickCount64() + 5000;
            while (GetTickCount64() < deadline)
            {
                Sleep(50);
                ULONGLONG t = GetTickCount64();
                BOOL hit = FALSE;
                AcquireSRWLockShared(&FtpCacheLock());
                for (auto const &entry : FtpCacheEntries())
                {
                    if (0 == StrCmp(entry.path, key) && 0 == StrCmp(entry.site, site) && FtpCacheFresh(t, entry.tick, FtpCacheTtlMs()))
                    {
                        out = entry.items;
                        hit = TRUE;
                        break;
                    }
                }
                ReleaseSRWLockShared(&FtpCacheLock());
                if (hit)
                {
                    ProbeLog(L"[CACHE] expand waited for warm site='%s' path='%s' n=%u", site, key, (UINT)out.size());
                    return TRUE;
                }
            }
            ProbeLog(L"[CACHE] expand warm wait timed out site='%s' path='%s' -> sync LIST", site, key);
        }
    }

    FTPENTRY first = {};
    FtpListCached(site, key, &first, 1);

    AcquireSRWLockShared(&FtpCacheLock());
    for (auto const &entry : FtpCacheEntries())
    {
        if (0 == StrCmp(entry.path, key) && 0 == StrCmp(entry.site, site) && FtpCacheFresh(now, entry.tick, FtpCacheTtlMs()))
        {
            out = entry.items;
            ReleaseSRWLockShared(&FtpCacheLock());
            return TRUE;
        }
    }
    ReleaseSRWLockShared(&FtpCacheLock());
    return FALSE;
}

// 枚举用的"先内存、再磁盘"快照读取（EnumObjects 走这条）。
//
// 为什么必须读磁盘：EnumObjects 以前只调 FtpCachePeekAll（纯内存、明确无磁盘回退），
// 于是"关掉资源管理器窗口再打开"必然是冷目录 —— 哪怕磁盘上的快照是几秒前刚写的，
// 首屏也得先显示"正在载入…"占位、再等后台把同一个目录重新拉一遍。
// 用户看到的就是"缓存完全没有持久化"。
//
// 保护：磁盘快照超过 8 MB（≈1.1 万项）就不在 UI 线程上搬，仍然交给后台预取 ——
// 本地文件读虽然快，也不能让一个超大目录把资源管理器的 UI 线程占住。
inline BOOL FtpCachePeekAllOrDisk(PCWSTR site, PCWSTR path, std::vector<FTPENTRY> &out, ULONGLONG *ageMsOut = NULL)
{
    if (FtpCachePeekAll(site, path, out, ageMsOut)) return TRUE;

    WCHAR file[MAX_PATH] = {};
    if (FtpMetadataCacheFile(site, path, file, ARRAYSIZE(file)))
    {
        WIN32_FILE_ATTRIBUTE_DATA a = {};
        if (GetFileAttributesExW(file, GetFileExInfoStandard, &a))
        {
            ULONGLONG size = ((ULONGLONG)a.nFileSizeHigh << 32) | a.nFileSizeLow;
            if (size > 8ULL * 1024 * 1024) { out.clear(); return FALSE; }
        }
    }

    ULONGLONG age = 0;
    if (!FtpDiskCacheLoad(site, path, out, FtpCacheDiskMaxAgeMs(), &age) || out.empty()) return FALSE;
    if (ageMsOut) *ageMsOut = age;
    FtpCachePromote(site, path, out);   // 回填内存，后续查询直接命中
    ProbeLog(L"[CACHE] disk snapshot hit site='%s' path='%s' n=%u ageMs=%llu", site, path, (UINT)out.size(), age);
    return TRUE;
}
