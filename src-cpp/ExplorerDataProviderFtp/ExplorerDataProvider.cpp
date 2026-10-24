/**************************************************************************
    THIS CODE AND INFORMATION IS PROVIDED "AS IS" WITHOUT WARRANTY OF
   ANY KIND, EITHER EXPRESSED OR IMPLIED, INCLUDING BUT NOT LIMITED TO
   THE IMPLIED WARRANTIES OF MERCHANTABILITY AND/OR FITNESS FOR A
   PARTICULAR PURPOSE.

   (c) Microsoft Corporation. All Rights Reserved.
**************************************************************************/

#include <windows.h>
#include <shlobj.h>
#include <shobjidl_core.h>
#include <propkey.h>
#include <shlwapi.h>
#include <strsafe.h>
#include <shellapi.h>
#include <new>  // std::nothrow
#include <string>
#include <vector>
#include <map>
#include <time.h>
#include "FtpMeta.h"
#include "FtpSites.h"
#include "ColumnModel.h"
#include "SizeFormat.h"
#include "TimeDisplay.h"
#include "PidlItem.h"   // FVITEMID / MYOBJID 的唯一权威定义（右键菜单读同一份布局）

#include "resource.h"
#include "Utils.h"
#include "ProbeLog.h"
#include "Category.h"
#include "Guid.h"
#include "fvcommands.h"
#include "RemoteDataObject.h"

// background context menu wrapper (defined in ContextMenu.cpp)
HRESULT CFolderViewImplBgMenu_Create(IContextMenu *pDef, PCIDLIST_ABSOLUTE pidlFolder, int level, REFIID riid, void **ppv);

// CF_HDROP upload pipeline (defined in ContextMenu.cpp) — shared by the
// background-menu paste and the folder IDropTarget so both entries behave
// identically (single implementation per function).
void PasteDataObjectToFolder(HWND hwnd, PCWSTR site, PCWSTR folder, IDataObject *pdo, PIDLIST_ABSOLUTE notifyPidl);

// Native command-bar Delete is not an IContextMenu verb.  Explorer routes it
// through the folder's ITransferSource, then hands that object the selected
// IShellItem.  Keep the actual remote mutation in ContextMenu.cpp, next to the
// existing right-click Delete implementation, so both entry points share the
// same CLI/cache/refresh semantics.
HRESULT DeleteRemoteShellItem(IShellItem *psiSource, PIDLIST_ABSOLUTE notifyPidl,
                              TRANSFER_SOURCE_FLAGS flags);


HRESULT CFolderViewCB_CreateInstance(REFIID riid, void **ppv);


// MYOBJID / FVITEMID 见 PidlItem.h —— 那份布局由本文件与 ContextMenu.cpp 共用，
// 定义只能有一处（2026-09-27：两处各写一份，插字段时漏改一处，右键菜单读错名字）。

class CFolderViewImplFolder : public IShellFolder2,
                              public IPersistFolder2,
                              public IExplorerPaneVisibility
{
public:
    CFolderViewImplFolder(UINT nLevel, PCWSTR pszSite, PCWSTR pszRemotePath);

    // IUnknown methods
    IFACEMETHODIMP QueryInterface(REFIID riid, void **ppv);
    IFACEMETHODIMP_(ULONG) AddRef();
    IFACEMETHODIMP_(ULONG) Release();

    // IShellFolder
    IFACEMETHODIMP ParseDisplayName(HWND hwnd, IBindCtx *pbc, PWSTR pszName,
                                    ULONG *pchEaten, PIDLIST_RELATIVE *ppidl, ULONG *pdwAttributes);
    IFACEMETHODIMP EnumObjects(HWND hwnd, DWORD grfFlags, IEnumIDList **ppenumIDList);
    IFACEMETHODIMP BindToObject(PCUIDLIST_RELATIVE pidl, IBindCtx *pbc, REFIID riid, void **ppv);
    IFACEMETHODIMP BindToStorage(PCUIDLIST_RELATIVE pidl, IBindCtx *pbc, REFIID riid, void **ppv);
    IFACEMETHODIMP CompareIDs(LPARAM lParam, PCUIDLIST_RELATIVE pidl1, PCUIDLIST_RELATIVE pidl2);
    IFACEMETHODIMP CreateViewObject(HWND hwnd, REFIID riid, void **ppv);
    IFACEMETHODIMP GetAttributesOf(UINT cidl, PCUITEMID_CHILD_ARRAY apidl, ULONG *rgfInOut);
    IFACEMETHODIMP GetUIObjectOf(HWND hwnd, UINT cidl, PCUITEMID_CHILD_ARRAY apidl,
                                 REFIID riid, UINT* prgfInOut, void **ppv);
    IFACEMETHODIMP GetDisplayNameOf(PCUITEMID_CHILD pidl, SHGDNF shgdnFlags, STRRET *pName);
    IFACEMETHODIMP SetNameOf(HWND hwnd, PCUITEMID_CHILD pidl, PCWSTR pszName, DWORD uFlags, PITEMID_CHILD * ppidlOut);

    // IShellFolder2
    IFACEMETHODIMP GetDefaultSearchGUID(GUID *pGuid);
    IFACEMETHODIMP EnumSearches(IEnumExtraSearch **ppenum);
    IFACEMETHODIMP GetDefaultColumn(DWORD dwRes, ULONG *pSort, ULONG *pDisplay);
    IFACEMETHODIMP GetDefaultColumnState(UINT iColumn, SHCOLSTATEF *pbState);
    IFACEMETHODIMP GetDetailsEx(PCUITEMID_CHILD pidl, const PROPERTYKEY *pkey, VARIANT *pv);
    IFACEMETHODIMP GetDetailsOf(PCUITEMID_CHILD pidl, UINT iColumn, SHELLDETAILS *pDetails);
    IFACEMETHODIMP MapColumnToSCID(UINT iColumn, PROPERTYKEY *pkey);

    // IPersist
    IFACEMETHODIMP GetClassID(CLSID *pClassID);

    // IPersistFolder
    IFACEMETHODIMP Initialize(PCIDLIST_ABSOLUTE pidl);

    // IPersistFolder2
    IFACEMETHODIMP GetCurFolder(PIDLIST_ABSOLUTE *ppidl);

    // IExplorerPaneVisibility (Ribbon opt-in, see MSDN "Extending the Ribbon")
    IFACEMETHODIMP GetPaneState(REFEXPLORERPANE ep, EXPLORERPANESTATE *pps);

    // IDList constructor public for the enumerator object
    HRESULT CreateChildID(PCWSTR pszName, int nLevel, int nSize, int nSides, BOOL fIsFolder, PITEMID_CHILD *ppidl);

private:
    ~CFolderViewImplFolder();

    HRESULT _GetName(PCUIDLIST_RELATIVE pidl, PWSTR pszName, int cchMax);
    HRESULT _GetName(PCUIDLIST_RELATIVE pidl, PWSTR *pszName);
    HRESULT _GetSides(PCUIDLIST_RELATIVE pidl, int* pSides);
    HRESULT _GetLevel(PCUIDLIST_RELATIVE pidl, int* pLevel);
    HRESULT _GetSize(PCUIDLIST_RELATIVE pidl, int* pSize);
    HRESULT _GetFolderness(PCUIDLIST_RELATIVE pidl, BOOL* pfIsFolder);
    HRESULT _ValidatePidl(PCUIDLIST_RELATIVE pidl);
    PCFVITEMID _IsValid(PCUIDLIST_RELATIVE pidl);

    HRESULT _GetColumnDisplayName(PCUITEMID_CHILD pidl, const PROPERTYKEY* pkey, VARIANT* pv, WCHAR* pszRet, UINT cch);

    // 显示列号 -> 语义属性号（站点自定义列顺序的翻译入口）。越界返回 -1，
    // Explorer 靠这个知道"没有更多列"。列宽/表头/取值/排序/SCID 全部走它。
    int SemanticColumn(UINT iColumn) const;

    long                m_cRef;
    int                 m_nLevel;
    PIDLIST_ABSOLUTE    m_pidl;             // where this folder is in the name space
    // Recent-enumeration snapshot (name -> isFolder) for this view. Explorer
    // resolves an item's FORPARSING name back through ParseDisplayName to
    // verify identity (MSDN: "ParseDisplayName implicitly validates the
    // existence of the item"). Round-tripping through the cache/network can
    // miss or fail right when the shell validates a fresh item, making it look
    // invalid until a second activation. This snapshot answers instantly and
    // deterministically for items this view just enumerated.
    std::vector<std::pair<std::wstring, BOOL>> m_recentItems;
    PWSTR               m_rgNames[MAX_OBJS];
    WCHAR               m_szModuleName[MAX_PATH];
    WCHAR               m_szRemotePath[512];
    WCHAR               m_szSiteName[64];   // empty only at level 0 (site picker)
};

typedef struct
{
    int     nLevel;
    DWORD   dwMode;       // unix permission bits
    ULONGLONG dwSize;    // bytes
    DWORD   dwMtime;      // unix epoch seconds
    int     serverOffsetMinutes;   // 服务器时区偏移（分钟），-1 = 未探测（见 TimeDisplay.h）
    DWORD   dwUid;        // 0 = unknown (FTP)
    DWORD   dwGid;
    BOOL    fIsFolder;
    BOOL    fIsSymlink;
    WCHAR   szOwner[40];
    WCHAR   szGroup[40];
    WCHAR   szName[MAX_PATH];
} ITEMDATA;

// ── 冷目录的「正在载入…」占位条目 ────────────────────────────────────────────
// 为什么需要：冷目录时若返回空枚举器，用户在慢目录（尤其 FTP 无流式列表）上会以为
// "这个目录是空的"，这是误导。返回一个占位条目，用户一眼知道在加载。
//
// 保证（结构性，不靠"看名字猜"）：
//   1) 身份标记是 **ITEMDATA.nLevel = ERF_LEVEL_PLACEHOLDER(-1)** —— 真实条目永远 >= 0，
//      所以任何拿到 PIDL 的入口都能可靠识别它；
//   2) 它**只在缓存未命中的分支里生成**，不写缓存、不发给远端、不参与传输/复制；
//      预取完成 → SHCNE_UPDATEDIR → 重新枚举走暖路径 → 它自然消失（不存在"残留"路径）；
//   3) 名字层的兜底检查：暖路径与缓存写入处若见到占位名，直接丢弃并记 `[PLACEHOLDER] STALE`，
//      防止将来有人把它漏进真实数据（这是用户要求的"后端二次检查"）。
//   4) 只读：属性返回 0（不可重命名/删除/拖动），右键与数据对象一律拒绝。
#define ERF_LEVEL_PLACEHOLDER (-1)
static BOOL IsPlaceholderLevel(int nLevel) { return nLevel == ERF_LEVEL_PLACEHOLDER; }

// 占位条目的显示名（同时作为名字层兜底检查的依据）。
static PCWSTR PlaceholderName()
{
    return ExplorerUiText(L"正在载入…（后台读取中）", L"Loading… (reading in background)");
}
static BOOL IsPlaceholderName(PCWSTR name)
{
    if (!name || !name[0]) return FALSE;
    return 0 == StrCmpW(name, PlaceholderName());
}

static DWORD ModeFromString(const WCHAR *pszMode)
{
    DWORD mode = 0;
    if (!pszMode) return 0;
    for (int i = 0; i < 9; i++)
    {
        if (pszMode[i + 1] != L'-')
        {
            mode |= (0400 >> i);
        }
    }
    return mode;
}

static int RunFtpOperation(PCWSTR site, PCWSTR verb, PCWSTR path1, PCWSTR path2)
{
    WCHAR cmd[2400];
    HRESULT hr = path2 && path2[0]
        ? StringCchPrintf(cmd, ARRAYSIZE(cmd), L"\"%s\" %s \"%s\" \"%s\" \"%s\"", GetCliPath(), verb, site, path1, path2)
        : StringCchPrintf(cmd, ARRAYSIZE(cmd), L"\"%s\" %s \"%s\" \"%s\"", GetCliPath(), verb, site, path1);
    if (FAILED(hr)) return -1;
    ProbeLog(L"[FTP] operation cmd='%s'", cmd);
    STARTUPINFOW si = { sizeof(si) }; PROCESS_INFORMATION pi = {};
    BOOL ok = CreateProcessW(NULL, cmd, NULL, NULL, FALSE, CREATE_NO_WINDOW, NULL, NULL, &si, &pi);
    if (!ok)
    {
        ProbeLog(L"[FTP] operation CreateProcess failed err=%lu", GetLastError());
        return -1;
    }
    DWORD wait = WaitForSingleObject(pi.hProcess, 30000);
    if (wait == WAIT_TIMEOUT)
    {
        ProbeLog(L"[FTP] operation timed out; terminating process");
        TerminateProcess(pi.hProcess, 1);
        WaitForSingleObject(pi.hProcess, 2000);
    }
    DWORD code = 1; GetExitCodeProcess(pi.hProcess, &code);
    CloseHandle(pi.hThread); CloseHandle(pi.hProcess);
    ProbeLog(L"[FTP] op=%s path1='%s' path2='%s' wait=%lu exit=%u", verb, path1, path2 ? path2 : L"", wait, code);
    return code == 0 ? 0 : -1;
}
static BOOL GetItemMeta(PCWSTR site, PCWSTR path, PCWSTR name, ITEMDATA *out,
                        PIDLIST_ABSOLUTE notifyPidl = NULL)
{
    if (!out) return FALSE;
    ZeroMemory(out, sizeof(*out));
    if (!name || !name[0]) return FALSE;
    if (!site || !site[0]) ProbeLog(L"[WARN] GetItemMeta EMPTY-SITE path='%s' name='%s'", path ? path : L"/", name);
    PCWSTR full = (path && path[0]) ? path : L"/";
    FTPENTRY found;
    // Fast path: lock-shared single-item lookup, NO full-listing copy. This
    // runs per rendered item (icon + each Details cell), so O(n) copy per
    // query would make large directories unusable (2026-09-04).
    if (!FtpCacheFindOne(site, full, name, &found))
    {
        // Cold item: the directory listing for this item is not in memory.
        // NEVER do a synchronous fetch here — this runs on the shell UI thread
        // (per rendered item: icon + every Details cell, plus the sort
        // comparison). Warm the cache in the background and blank the value for
        // now; the UPDATEDIR notify re-reads it once the listing lands.
        ProbeLog(L"[MISS] GetItemMeta deferred(cold) site='%s' path='%s' name='%s'",
                 site ? site : L"", full, name);
        {
            // 取证（限流：同目录 2 秒最多一行）：这一行出现 = 第一屏有一项拿不到元数据。
            // 用户报的"只有名称列有内容"就是它大面积出现、而 UPDATEDIR 又没来救场的形态。
            static WCHAR s_lastPath[600] = {};
            static ULONGLONG s_lastTick = 0;
            ULONGLONG now = GetTickCount64();
            if (0 != StrCmpW(s_lastPath, full) || now - s_lastTick > 2000)
            {
                StringCchCopyW(s_lastPath, ARRAYSIZE(s_lastPath), full);
                s_lastTick = now;
                ErfProbeLog(L"[COL] 元数据缺失(冷) site='%s' path='%s' 首个缺名='%s'（已请后台预取，等 UPDATEDIR 补列）",
                            site ? site : L"", full, name);
            }
        }
        // **必须把所在目录的 PIDL 传下去**：只补缓存不发 UPDATEDIR，视图就永远停在
        // "只有名称列"上（缓存其实已经好了，F5 才显示 —— 用户 2026-10-11 报的偶发现象，
        // 上面那句注释描述的正是本该发生、但当时没发生的动作）。
        // 队列有上限（同 key 最多 8 条，见 FtpPrefetchNotifyAdd），逐项未命中不会攒成通知风暴。
        if (site && site[0]) FtpPrefetchQuiet(site, full, notifyPidl);
        return FALSE;
    }
    out->dwMode = found.dwMode; out->dwMtime = found.dwMtime; out->dwSize = found.dwSize;
    out->serverOffsetMinutes = found.serverOffsetMinutes;   // 「服务器时区」口径要用
    out->dwUid = found.dwUid; out->dwGid = found.dwGid;
    out->fIsFolder = found.fIsFolder; out->fIsSymlink = found.fIsSymlink;
    StringCchCopy(out->szOwner, ARRAYSIZE(out->szOwner), found.szOwner);
    StringCchCopy(out->szGroup, ARRAYSIZE(out->szGroup), found.szGroup);
    StringCchCopy(out->szName, ARRAYSIZE(out->szName), found.szName);
    return TRUE;
}
// ---- server-style addressing helpers (used by GetDisplayNameOf and
// GetUIObjectOf's IPropertyStore branch, so defined before both) ------------

static void FormatMode(DWORD mode, BOOL folder, BOOL symlink, PWSTR out, UINT cch);  // fwd
static BOOL GetFriendlyType(PCWSTR name, BOOL fIsFolder, PWSTR out, UINT cch);        // fwd
static BOOL GetSiteColumnValue(PCWSTR siteName, UINT col, PWSTR out, UINT cch);       // fwd

static PCFVITEMID IsOursItem(PCUIDLIST_RELATIVE p)
{
    return (p && p->mkid.cb >= FIELD_OFFSET(FVITEMID, szName) + sizeof(WCHAR) &&
            ((PCFVITEMID)p)->MyObjID == MYOBJID) ? (PCFVITEMID)p : NULL;
}

// ── 按扩展名解析"系统关联图标" ───────────────────────────────────────────────
// 远程文件在本机并不存在，所以必须带 SHGFI_USEFILEATTRIBUTES：加了它，SHGetFileInfo
// 只按扩展名去查注册表里的文件关联，完全不碰文件系统 —— 这是它能用于远程的前提。
//
// 返回"位置 + 索引"而不是 HICON：IExtractIcon::GetIconLocation 的契约本身就是返回位置，
// 由 explorer 自己加载。本扩展跑在 explorer 进程里，一旦 DLL 被卸载，我们自己持有的
// 任何 HICON 都会变成野句柄。
//
// 缓存是必须的：一个目录里扩展名高度重复（几十个 .jpg），不缓存就是每项一次系统查询。
struct ErfIconLocation
{
    std::wstring path;
    int index;
};

static BOOL ErfResolveIconByExtension(PCWSTR extension, ErfIconLocation &out)
{
    static SRWLOCK s_lock = SRWLOCK_INIT;
    static std::map<std::wstring, ErfIconLocation> s_hits;
    static std::map<std::wstring, BOOL> s_misses;   // 记住查不到的，别反复查

    std::wstring key = extension ? extension : L"";
    for (size_t i = 0; i < key.size(); ++i)
    {
        WCHAR c = key[i];
        if (c >= L'A' && c <= L'Z') key[i] = (WCHAR)(c - L'A' + L'a');
    }

    AcquireSRWLockShared(&s_lock);
    std::map<std::wstring, ErfIconLocation>::const_iterator hit = s_hits.find(key);
    BOOL found = (hit != s_hits.end());
    if (found) out = hit->second;
    BOOL knownMiss = (s_misses.find(key) != s_misses.end());
    ReleaseSRWLockShared(&s_lock);

    if (found) return TRUE;
    if (knownMiss) return FALSE;

    // 文件名本身无所谓，系统只看最后那个扩展名。
    WCHAR probeName[MAX_PATH] = {};
    if (key.empty()) StringCchCopyW(probeName, ARRAYSIZE(probeName), L"erf");
    else StringCchPrintfW(probeName, ARRAYSIZE(probeName), L"erf%s", key.c_str());

    SHFILEINFO sfi = {};
    BOOL ok = SHGetFileInfoW(probeName, FILE_ATTRIBUTE_NORMAL, &sfi, sizeof(sfi),
                             SHGFI_ICONLOCATION | SHGFI_USEFILEATTRIBUTES | SHGFI_LARGEICON)
              && sfi.szDisplayName[0];

    ErfIconLocation resolved = {};
    if (ok) { resolved.path = sfi.szDisplayName; resolved.index = sfi.iIcon; }

    AcquireSRWLockExclusive(&s_lock);
    if (ok) s_hits[key] = resolved; else s_misses[key] = TRUE;
    ReleaseSRWLockExclusive(&s_lock);

    if (ok) out = resolved;
    return ok;
}

// ── 把图标交回 shell 的正确姿势：自定义 IExtractIconW + GIL_NOTFILENAME ─────────
// 为什么非走这条路（三条都被实测堵死，别再试）：
//   1) SHGetFileInfoW(SHGFI_ICONLOCATION | SHGFI_USEFILEATTRIBUTES) 在本机（Win10 19045）
//      **返回成功、szDisplayName 却是空串**，只留下一个下标 —— 旧代码那句
//      `&& sfi.szDisplayName[0]` 因此恒为假，所有远程文件一律回退 shell32,1 通用白纸。
//      这不是配置问题：现代关联在注册表里存的是 AppUserModelID
//      （AssocQueryString(ASSOCSTR_ICON, ".py") 直接返回 "Microsoft.VisualStudioCode"），
//      压根没有"某个 dll 的第 N 个资源"可指。
//   2) GetIconLocation 返回 S_FALSE 指望 shell 来调 DrawIcon —— 实测 explorer 一次都没调
//      DrawIcon（日志里连一条痕迹都没有），它直接用自己的通用图标。
//   3) 借 IDefaultExtractIconInit::SetFlags(GIL_NOTFILENAME) 传下标 —— SetNormalIcon/SetFlags
//      都返回 S_OK，图标却照旧是白纸：那个对象只会"从文件里取图标"，NULL 文件名对它没意义。
//
// 剩下的机制是 GIL_NOTFILENAME 的完整语义：带这个标志时 shell 不去开文件，
// 而是回头调 **IExtractIcon::Extract** 向我们要 HICON。而 HICON 恰好拿得到 ——
// SHGetFileInfoW(SHGFI_ICON | SHGFI_USEFILEATTRIBUTES) 实测对 .tgz/.md/.py/.pdf 都能
// 返回真图标句柄，且它就是 shell 给本地同名文件用的那一枚。
static HICON ErfLoadIconByExtension(PCWSTR probeName, UINT sizeFlag);

class CErfExtractIcon : public IExtractIconW
{
public:
    explicit CErfExtractIcon(PCWSTR probeName) : m_cRef(1) { StringCchCopyW(m_probe, ARRAYSIZE(m_probe), probeName); }

    IFACEMETHODIMP QueryInterface(REFIID riid, void **ppv)
    {
        static const QITAB qit[] = { QITABENT(CErfExtractIcon, IExtractIconW), { 0 } };
        return QISearch(this, qit, riid, ppv);
    }
    IFACEMETHODIMP_(ULONG) AddRef() { return InterlockedIncrement(&m_cRef); }
    IFACEMETHODIMP_(ULONG) Release()
    {
        ULONG cRef = InterlockedDecrement(&m_cRef);
        if (!cRef) delete this;
        return cRef;
    }

    IFACEMETHODIMP GetIconLocation(UINT, PWSTR pszIconFile, UINT cchMax, int *piIndex, UINT *pwFlags)
    {
        if (pszIconFile && cchMax) StringCchCopyNW(pszIconFile, cchMax, m_probe, ARRAYSIZE(m_probe));
        *piIndex = 0;
        *pwFlags = GIL_NOTFILENAME;   // 别去开这个"文件"，来调 Extract 要图标
        return S_OK;
    }

    IFACEMETHODIMP Extract(PCWSTR, UINT, HICON *phiconLarge, HICON *phiconSmall, UINT)
    {
        if (phiconLarge) *phiconLarge = ErfLoadIconByExtension(m_probe, SHGFI_LARGEICON);
        if (phiconSmall) *phiconSmall = ErfLoadIconByExtension(m_probe, SHGFI_SMALLICON);
        BOOL any = (phiconLarge && *phiconLarge) || (phiconSmall && *phiconSmall);

        static LONG s_logged = 0;     // 每项都可能走到，只留前几条证明"确实被调了"
        if (InterlockedIncrement(&s_logged) <= 8)
            ProbeLog(L"[ICON] Extract %s large=%p small=%p", m_probe,
                     phiconLarge ? *phiconLarge : NULL, phiconSmall ? *phiconSmall : NULL);
        return any ? S_OK : E_FAIL;
    }

    IFACEMETHODIMP DrawIcon(HICON, UINT) { return E_NOTIMPL; }

private:
    ~CErfExtractIcon() {}

    LONG  m_cRef;
    WCHAR m_probe[64];
};

// 探针对象名（"erf.md" 这种本机并不存在的名字）交给 shell，只要扩展名对得上；
// 返回的 HICON 归调用方（shell）销毁，所以这里一次一枚、不做缓存。
static HICON ErfLoadIconByExtension(PCWSTR probeName, UINT sizeFlag)
{
    SHFILEINFO sfi = {};
    if (SHGetFileInfoW(probeName, FILE_ATTRIBUTE_NORMAL, &sfi, sizeof(sfi),
                       SHGFI_ICON | SHGFI_USEFILEATTRIBUTES | sizeFlag) && sfi.hIcon)
        return sfi.hIcon;
    return NULL;
}

static BOOL GetPidlSite(PCIDLIST_ABSOLUTE abs, PWSTR out, UINT cch)
{
    out[0] = 0;
    PCUIDLIST_RELATIVE p = (PCUIDLIST_RELATIVE)abs;
    while (p && p->mkid.cb)
    {
        PCFVITEMID it = IsOursItem(p);
        if (it) { StringCchCopyN(out, cch, it->szName, it->cchName); return out[0] != 0; }
        p = ILNext(p);
    }
    return FALSE;
}
static void GetPidlPath(PCIDLIST_ABSOLUTE abs, PWSTR out, UINT cch)
{
    out[0] = 0;
    PCUIDLIST_RELATIVE p = (PCUIDLIST_RELATIVE)abs;
    BOOL first = TRUE;
    BOOL absRoot = FALSE;
    while (p && p->mkid.cb)
    {
        PCFVITEMID it = IsOursItem(p);
        if (it)
        {
            WCHAR name[256];
            StringCchCopyN(name, ARRAYSIZE(name), it->szName, it->cchName);
            if (it->fAbsRoot) absRoot = TRUE;
            if (name[0] && !first) { StringCchCat(out, cch, L"/"); StringCchCat(out, cch, name); }
            first = FALSE;
        }
        p = ILNext(p);
    }
    if (!out[0]) StringCchCopy(out, cch, L"/");

    // PIDLs store path components relative to the configured site root.
    // Shell extensions must pass the actual remote path to the CLI.
    // fAbsRoot 的项（地址栏输入的、起始路径之外的路径）已经是服务器绝对路径，
    // 不能再补一次站点起始路径 —— 那个前缀是给"相对站点根"的普通项准备的。
    WCHAR site[64] = {};
    if (!absRoot && GetPidlSite(abs, site, ARRAYSIZE(site)))
    {
        const FTPSITE *s = FtpSiteFind(site);
        if (s && s->startPath[0] && StrCmp(s->startPath, L"/") != 0)
        {
            if (StrCmp(out, L"/") == 0)
            {
                StringCchCopy(out, cch, s->startPath);
            }
            else
            {
                WCHAR relative[600] = {}, base[256] = {};
                StringCchCopy(relative, ARRAYSIZE(relative), out);
                StringCchCopy(base, ARRAYSIZE(base), s->startPath);
                while (lstrlen(base) > 1 && base[lstrlen(base) - 1] == L'/')
                    base[lstrlen(base) - 1] = L'\0';
                StringCchPrintf(out, cch, L"%s%s", base, relative);
            }
        }
    }
}

// Per-item IPropertyStore so the standard Properties dialog will open for our
// items (and then load the registered property sheet handler with the
// Permissions page). Read-only: values come from the cached directory snapshot.
class CFolderViewImplPropStore : public IPropertyStore
{
public:
    CFolderViewImplPropStore(PCWSTR site, PCWSTR folder, PCWSTR name) : ref(1)
    {
        StringCchCopy(szSite, ARRAYSIZE(szSite), site);
        StringCchCopy(szFolder, ARRAYSIZE(szFolder), folder);
        StringCchCopy(szName, ARRAYSIZE(szName), name);
        GetItemMeta(site, folder, name, &meta);
    }
    HRESULT QueryInterface(REFIID r, void **p)
    {
        static const QITAB q[] = { QITABENT(CFolderViewImplPropStore, IPropertyStore), {0} };
        return QISearch(this, q, r, p);
    }
    ULONG AddRef() { return InterlockedIncrement(&ref); }
    ULONG Release() { long n = InterlockedDecrement(&ref); if (!n) delete this; return n; }

    // IPropertyStore
    HRESULT GetCount(DWORD *pcProps) { if (pcProps) *pcProps = 0; return S_OK; }
    HRESULT GetAt(DWORD, PROPERTYKEY *) { return E_NOTIMPL; }
    HRESULT GetValue(REFPROPERTYKEY key, PROPVARIANT *pv)
    {
        PropVariantInit(pv);
        // Site-picker item (no site segment): expose connection properties.
        if (!szSite[0])
        {
            if (IsEqualPropertyKey(key, PKEY_ItemNameDisplay) || IsEqualPropertyKey(key, PKEY_FileName))
            {
                pv->vt = VT_LPWSTR;
                return SHStrDup(szName, &pv->pwszVal);
            }
            if (IsEqualPropertyKey(key, PKEY_ItemType))
            {
                pv->vt = VT_LPWSTR;
                return SHStrDup(ExplorerText(L"type.connection", L"FTP 连接", L"FTP connection"), &pv->pwszVal);
            }
            const FTPSITE *s = FtpSiteFind(szName);
            if (s)
            {
                if (IsEqualPropertyKey(key, PKEY_Remote_SiteHost))  return SHStrDup(s->host, &pv->pwszVal);
                if (IsEqualPropertyKey(key, PKEY_Remote_SiteProto)) return SHStrDup(s->type, &pv->pwszVal);
                if (IsEqualPropertyKey(key, PKEY_Remote_SitePort))
                {
                    WCHAR buf[16];
                    StringCchPrintf(buf, ARRAYSIZE(buf), L"%d", s->port);
                    pv->vt = VT_LPWSTR;
                    return SHStrDup(buf, &pv->pwszVal);
                }
                if (IsEqualPropertyKey(key, PKEY_Remote_SiteUser))  return SHStrDup(s->user, &pv->pwszVal);
                if (IsEqualPropertyKey(key, PKEY_Remote_SiteStart)) return SHStrDup(s->startPath, &pv->pwszVal);
            }
            return S_OK;
        }
        if (IsEqualPropertyKey(key, PKEY_ItemNameDisplay) || IsEqualPropertyKey(key, PKEY_FileName))
        {
            pv->vt = VT_LPWSTR;
            return SHStrDup(szName, &pv->pwszVal);
        }
        if (IsEqualPropertyKey(key, PKEY_ItemType))
        {
            pv->vt = VT_LPWSTR;
            return SHStrDup(meta.fIsSymlink ? ExplorerText(L"type.symbolic_link", L"符号链接", L"Symbolic Link") : (meta.fIsFolder ? ExplorerText(L"type.folder", L"文件夹", L"Folder") : ExplorerText(L"type.file", L"文件", L"File")), &pv->pwszVal);
        }
        if (IsEqualPropertyKey(key, PKEY_Size))
        {
            pv->vt = VT_UI8;
            pv->uhVal.QuadPart = meta.dwSize;
            return S_OK;
        }
        if (IsEqualPropertyKey(key, PKEY_DateModified))
        {
            pv->vt = VT_FILETIME;
            ULONGLONG ft = ((ULONGLONG)meta.dwMtime) * 10000000ULL + 116444736000000000ULL;
            pv->filetime.dwLowDateTime = (DWORD)(ft & 0xFFFFFFFF);
            pv->filetime.dwHighDateTime = (DWORD)(ft >> 32);
            return S_OK;
        }
        if (IsEqualPropertyKey(key, PKEY_Remote_Permissions))
        {
            pv->vt = VT_LPWSTR;
            WCHAR mode[16];
            FormatMode(meta.dwMode, meta.fIsFolder, meta.fIsSymlink, mode, ARRAYSIZE(mode));
            return SHStrDup(mode, &pv->pwszVal);
        }
        if (IsEqualPropertyKey(key, PKEY_Remote_Type))
        {
            pv->vt = VT_LPWSTR;
            WCHAR type[128];
            GetFriendlyType(szName, meta.fIsFolder, type, ARRAYSIZE(type));
            return SHStrDup(type, &pv->pwszVal);
        }
        if (IsEqualPropertyKey(key, PKEY_Remote_OwnerUid))
        {
            pv->vt = VT_LPWSTR;
            WCHAR buf[16] = {};
            if (meta.dwUid != 0xFFFFFFFF) StringCchPrintf(buf, ARRAYSIZE(buf), L"%u", meta.dwUid);
            return SHStrDup(buf, &pv->pwszVal);
        }
        if (IsEqualPropertyKey(key, PKEY_Remote_GroupGid))
        {
            pv->vt = VT_LPWSTR;
            WCHAR buf[16] = {};
            if (meta.dwGid != 0xFFFFFFFF) StringCchPrintf(buf, ARRAYSIZE(buf), L"%u", meta.dwGid);
            return SHStrDup(buf, &pv->pwszVal);
        }
        return S_OK;
    }
    HRESULT SetValue(REFPROPERTYKEY, const PROPVARIANT &) { return STG_E_ACCESSDENIED; }
    HRESULT Commit() { return E_NOTIMPL; }

private:
    ~CFolderViewImplPropStore() { }
    long ref;
    WCHAR szSite[64];
    WCHAR szFolder[512];
    WCHAR szName[MAX_PATH];
    ITEMDATA meta;
};

static void FormatMode(DWORD mode, BOOL folder, BOOL symlink, PWSTR out, UINT cch)
{
    WCHAR type = symlink ? L'l' : (folder ? L'd' : L'-');
    StringCchPrintf(out, cch, L"%c%c%c%c%c%c%c%c%c%c", type,
        (mode & 0400) ? L'r' : L'-', (mode & 0200) ? L'w' : L'-', (mode & 0100) ? L'x' : L'-',
        (mode & 0040) ? L'r' : L'-', (mode & 0020) ? L'w' : L'-', (mode & 0010) ? L'x' : L'-',
        (mode & 0004) ? L'r' : L'-', (mode & 0002) ? L'w' : L'-', (mode & 0001) ? L'x' : L'-');
}
// 大小显示：口径（1024/1000、KB/kB/KiB）与格式化集中在 SizeFormat.h ——
// 与客户端设置共用同一个注册表值（HKCU\Software\ExplorerRemoteFs\SizeFormat），
// C++ 侧与 CLI/客户端侧因此不会各写一套。属性页另给精确字节数。
static void FormatSize(ULONGLONG size, BOOL folder, PWSTR out, UINT cch)
{
    ErfFormatSize(size, folder, out, cch);
}
static void FormatMtime(DWORD mtime, int serverOffsetMinutes, PWSTR out, UINT cch)
{
    ErfFormatMtime(mtime, serverOffsetMinutes, out, cch);
}

class CFolderViewImplEnumIDList : public IEnumIDList
{
public:
    CFolderViewImplEnumIDList(DWORD grfFlags, int nCurrent, PCWSTR pszSite, PCWSTR pszPath, CFolderViewImplFolder *pFolderViewImplShellFolder);

    // IUnknown methods
    IFACEMETHODIMP QueryInterface(REFIID riid, void **ppv);
    IFACEMETHODIMP_(ULONG) AddRef();
    IFACEMETHODIMP_(ULONG) Release();

    // IEnumIDList
    IFACEMETHODIMP Next(ULONG celt, PITEMID_CHILD *rgelt, ULONG *pceltFetched);
    IFACEMETHODIMP Skip(DWORD celt);
    IFACEMETHODIMP Reset();
    IFACEMETHODIMP Clone(IEnumIDList **ppenum);

    HRESULT Initialize();

    // Pre-seed the enumerator with an already-materialized cache snapshot so
    // Initialize() does NOT re-fetch the listing (which could block the shell
    // UI thread on a cold multi-second pipe read). Used by EnumObjects' async
    // path: on a cache hit we seed here and skip the fetch; on a miss we leave
    // it empty and populate through FtpPrefetchQuiet + SHCNE_UPDATEDIR.
    void SeedData(std::vector<ITEMDATA> &&data);

private:
    ~CFolderViewImplEnumIDList();

    long m_cRef;
    DWORD m_grfFlags;
    int m_nItem;
    int m_nLevel;
    std::vector<ITEMDATA> m_aData;
    BOOL m_fSeeded;
    WCHAR m_szPath[512];
    WCHAR m_szSite[64];

    CFolderViewImplFolder *m_pFolder;
};

HRESULT CFolderViewImplFolder_CreateInstance(REFIID riid, void **ppv)
{
    *ppv = NULL;
    CFolderViewImplFolder* pFolderViewImplShellFolder = new (std::nothrow) CFolderViewImplFolder(0, L"", L"");
    HRESULT hr = pFolderViewImplShellFolder ? S_OK : E_OUTOFMEMORY;
    if (SUCCEEDED(hr))
    {
        hr = pFolderViewImplShellFolder->QueryInterface(riid, ppv);
        pFolderViewImplShellFolder->Release();
    }
    return hr;
}

CFolderViewImplFolder::CFolderViewImplFolder(UINT nLevel, PCWSTR pszSite, PCWSTR pszRemotePath) : m_cRef(1), m_nLevel(nLevel), m_pidl(NULL)
{
    DllAddRef();
    StringCchCopy(m_szSiteName, ARRAYSIZE(m_szSiteName), pszSite ? pszSite : L"");
    StringCchCopy(m_szRemotePath, ARRAYSIZE(m_szRemotePath), pszRemotePath ? pszRemotePath : L"");
    ZeroMemory(m_rgNames, sizeof(m_rgNames));
}

CFolderViewImplFolder::~CFolderViewImplFolder()
{
    CoTaskMemFree(m_pidl);
    for (int i = 0; i < ARRAYSIZE(m_rgNames); i++)
    {
        CoTaskMemFree(m_rgNames[i]);
    }
    DllRelease();
}

HRESULT CFolderViewImplFolder::QueryInterface(REFIID riid, void **ppv)
{
    static const QITAB qit[] =
    {
        QITABENT(CFolderViewImplFolder, IShellFolder),
        QITABENT(CFolderViewImplFolder, IShellFolder2),
        QITABENT(CFolderViewImplFolder, IPersist),
        QITABENT(CFolderViewImplFolder, IPersistFolder),
        QITABENT(CFolderViewImplFolder, IPersistFolder2),
        QITABENT(CFolderViewImplFolder, IExplorerPaneVisibility),
        { 0 },
    };
    return QISearch(this, qit, riid, ppv);
}

ULONG CFolderViewImplFolder::AddRef()
{
    return InterlockedIncrement(&m_cRef);
}

ULONG CFolderViewImplFolder::Release()
{
    long cRef = InterlockedDecrement(&m_cRef);
    if (0 == cRef)
    {
        delete this;
    }
    return cRef;
}

// 子段的路径：与 BindToObject 建子文件夹时**必须同一条规则**（站点根是 "/" 时不能拼出 "//x"）。
static void ChildRemotePath(PCWSTR parent, PCWSTR name, PWSTR out, UINT cch)
{
    if (!parent[0] || (parent[0] == L'/' && !parent[1]))
        StringCchPrintf(out, cch, L"/%s", name);
    else
        StringCchPrintf(out, cch, L"%s/%s", parent, name);
}

//  Translates a display name into an item identifier list.
HRESULT CFolderViewImplFolder::ParseDisplayName(HWND hwnd, IBindCtx *pbc, PWSTR pszName,
                                                ULONG *pchEaten, PIDLIST_RELATIVE *ppidl, ULONG *pdwAttributes)
try
{   // 2026-09-20 stop-the-bleed: no exception may ever escape back into the shell. /EHa lets catch(...) also catch SEH; the fault is logged by the VEH and the call fails cleanly.
    if (!pszName || !ppidl) return E_INVALIDARG;
    *ppidl = NULL;
    ProbeLog(L"[PARSE] enter level=%d name='%s'", m_nLevel, pszName);

    // Shell 把 "::{CLSID}\<name>" 拆开后交给命名空间的 pszName 可能带前导分隔符
    // （Win11 地址栏输入 ::{CLSID}\WSL:/path 就走到这里）。PathFindNextComponent 只认
    // 反斜杠：不先跳过它，component 会被切成一个空的 "\"，随后 FtpSiteFind("") 必然失败，
    // Shell 就报「找不到这个路径，请检查拼写」。
    // 这条修复来自 2026-09-19 的 a3904de，回滚时丢了 —— 比对 backup/today-before-rollback
    // 时找回来的（同批 8 个提交里只有这一处和 7f7891b 在 main 里没有等价实现）。
    PWSTR name = pszName;
    while (*name == L'\\' || *name == L'/') ++name;

    WCHAR component[MAX_PATH] = {};
    PWSTR next = PathFindNextComponent(name);
    HRESULT hr = (next && *next)
        ? StringCchCopyN(component, ARRAYSIZE(component), name, lstrlen(name) - lstrlen(next))
        : StringCchCopy(component, ARRAYSIZE(component), name);
    if (FAILED(hr)) return hr;
    PathRemoveBackslash(component);

    // 占位条目不是真实文件：绝不允许被解析成条目（否则 shell 会把它当对象缓存/绑定）。
    if (IsPlaceholderName(component))
    {
        ProbeLog(L"[PLACEHOLDER] ParseDisplayName rejected name='%s'", component);
        return E_INVALIDARG;
    }

    // Level 0 is the site picker: the first path segment must be a site name.
    if (m_nLevel == 0)
    {
        // The public ERF address form is "erf:<site>:/absolute/unix/path".
        // The registered URI handler normally converts it to the desktop-level
        // parsing name before launching Explorer. Accept it here as well so the
        // FTP root can parse a pasted address directly when it receives one.
        if (0 == StrCmpNIW(component, L"erf:", 4))
        {
            WCHAR target[MAX_PATH] = {};
            HRESULT ehr = StringCchCopy(target, ARRAYSIZE(target), component + 4);
            if (FAILED(ehr)) return ehr;
            ehr = StringCchCopy(component, ARRAYSIZE(component), target);
            if (FAILED(ehr)) return ehr;
        }

        // Address bar direct entry: "<site>:/unix/path".
        WCHAR *colon = wcschr(component, L':');
        if (colon && colon != component)
        {
            WCHAR site[64];
            StringCchCopyN(site, ARRAYSIZE(site), component, (int)(colon - component));
            const FTPSITE *s = FtpSiteFind(site);
            if (!s) return HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND);

            PIDLIST_RELATIVE result = NULL;
            hr = CreateChildID(site, 1, 1, 3, TRUE, &result);
            if (FAILED(hr)) return hr;

            // A public ERF address uses the SERVER'S absolute Unix path, while
            // the virtual site root can be configured at StartPath.  Do not
            // bind StartPath a second time: for a WSL site rooted at
            // /home/zhou, "WSL:/home/zhou/AI_work" must start with AI_work,
            // not attempt /home/zhou/home.
            PCWSTR pathToBind = colon + 1;
            WCHAR startPath[256] = {};
            StringCchCopy(startPath, ARRAYSIZE(startPath), s->startPath[0] ? s->startPath : L"/");
            size_t startLength = lstrlen(startPath);
            while (startLength > 1 && startPath[startLength - 1] == L'/')
                startPath[--startLength] = 0;

            // 起始路径之外的路径**不再拒绝**（对齐 WinSCP：起始路径只是默认落点，不是围栏）：
            // 改用"服务器绝对根"作为该 PIDL 段的路径基准（fAbsRoot），于是
            // "WSL:/etc" 会绑成 站点段(fAbsRoot) → etc，路径重建为 /etc。
            // 删除/chmod 的越界保护在服务侧（RemoteBridgeService.IsAtOrBelow），不在这里。
            BOOL absRoot = FALSE;
            if (StrCmpW(startPath, L"/") == 0)
            {
                while (*pathToBind == L'/') ++pathToBind;
            }
            else
            {
                if (0 != StrCmpNW(pathToBind, startPath, (int)startLength) ||
                    (pathToBind[startLength] && pathToBind[startLength] != L'/'))
                {
                    ProbeLog(L"[PARSE] path outside site root -> binding from server root; site='%s' start='%s' requested='%s'", site, startPath, pathToBind);
                    absRoot = TRUE;
                    while (*pathToBind == L'/') ++pathToBind;
                }
                else
                {
                    pathToBind += startLength;
                    while (*pathToBind == L'/') ++pathToBind;
                }
            }
            ((PFVITEMID)result)->fAbsRoot = absRoot;

            // Split the path RELATIVE TO THE SITE ROOT into segments and bind
            // them step by step.
            std::vector<std::wstring> segs;
            std::wstring cur;
            for (PCWSTR c = pathToBind; ; c++)
            {
                if (*c == L'/' || *c == 0) { if (!cur.empty()) segs.push_back(cur); cur.clear(); if (!*c) break; }
                else cur += *c;
            }
            IShellFolder *folder = NULL;
            hr = BindToObject(result, pbc, IID_PPV_ARGS(&folder));
            for (size_t k = 0; SUCCEEDED(hr) && k < segs.size(); k++)
            {
                PIDLIST_RELATIVE child = NULL;
                hr = folder->ParseDisplayName(hwnd, pbc, (PWSTR)segs[k].c_str(), NULL, &child, NULL);
                if (SUCCEEDED(hr))
                {
                    IShellFolder *nextFolder = NULL;
                    hr = folder->BindToObject(child, pbc, IID_PPV_ARGS(&nextFolder));
                    PIDLIST_RELATIVE combined = ILCombine(result, child);
                    ILFree(child);
                    if (!combined) hr = E_OUTOFMEMORY;
                    if (SUCCEEDED(hr)) { ILFree(result); result = combined; }
                    folder->Release();
                    folder = nextFolder;
                }
            }
            if (folder) folder->Release();
            if (SUCCEEDED(hr))
            {
                *ppidl = result;
                if (pchEaten) *pchEaten = (ULONG)lstrlen(pszName);
                if (pdwAttributes) *pdwAttributes = 0;
            }
            else if (result) ILFree(result);
            return hr;
        }

        const FTPSITE *site = FtpSiteFind(component);
        if (!site) return HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND);
        PIDLIST_RELATIVE current = NULL;
        // 2026-09-24: 子 ID 用规范站点名（site->name）——地址栏输入的大小写不再
        // 生成第二套站点身份，大小写同名站点不会串。
        hr = CreateChildID(site->name, 1, 1, 3, TRUE, &current);
        if (FAILED(hr)) return hr;
        if (next && *next)
        {
            IShellFolder *child = NULL;
            hr = BindToObject(current, pbc, IID_PPV_ARGS(&child));
            if (SUCCEEDED(hr))
            {
                PIDLIST_RELATIVE tail = NULL;
                hr = child->ParseDisplayName(hwnd, pbc, next, pchEaten, &tail, pdwAttributes);
                if (SUCCEEDED(hr)) { *ppidl = ILCombine(current, tail); ILFree(tail); }
                child->Release();
            }
            ILFree(current);
        }
        else *ppidl = current;
        return hr;
    }

    // Fast, deterministic identity resolution for items of the CURRENT view:
    // answer from the enumeration snapshot with no cache/network dependency.
    for (auto const &it : m_recentItems)
    {
        if (0 != StrCmp(it.first.c_str(), component)) continue;
        PIDLIST_RELATIVE current = NULL;
        hr = CreateChildID(component, m_nLevel + 1, 1, 3, it.second, &current);
        if (FAILED(hr))
        {
            ProbeLog(L"[PARSE] snapshot-create-fail name='%s' hr=0x%08X", component, hr);
            return hr;
        }
        if (next && *next)
        {
            IShellFolder *child = NULL;
            hr = BindToObject(current, pbc, IID_PPV_ARGS(&child));
            if (SUCCEEDED(hr))
            {
                PIDLIST_RELATIVE tail = NULL;
                hr = child->ParseDisplayName(hwnd, pbc, next, pchEaten, &tail, pdwAttributes);
                if (SUCCEEDED(hr)) { *ppidl = ILCombine(current, tail); ILFree(tail); }
                child->Release();
            }
            ILFree(current);
        }
        else
        {
            ProbeLog(L"[PARSE] snapshot-hit level=%d name='%s' folder=%d", m_nLevel, component, (int)it.second);
            *ppidl = current;
        }
        return hr;
    }
    std::vector<FTPENTRY> items;
    const ULONGLONG tList = GetTickCount64();
    if (!FtpListCachedAll(m_szSiteName, m_szRemotePath, items))
    {
        // Round-trip contract: Explorer resolves an item's FORPARSING name back
        // through ParseDisplayName to verify identity. A failure here makes the
        // item look invalid/reconciling to the shell.
        //
        // 但"父目录列不出来"不等于这一段不存在：它可以只是**可穿越、不可列**
        // （/mnt/sdb1 这类 711），而 /mnt/sdb1/zhou 本身完全可访问。这时改成直接问
        // 这一段自己 —— 与 WinSCP 对齐：直达深层路径靠 stat 全路径，不靠逐段列祖先。
        WCHAR candidate[512];
        FTPENTRY meta = {};
        ChildRemotePath(m_szRemotePath, component, candidate, ARRAYSIZE(candidate));
        if (FtpStatProbe(m_szSiteName, candidate, &meta))
        {
            ProbeLog(L"[PARSE] LIST-FAIL -> direct stat hit level=%d site='%s' path='%s' folder=%d link=%d",
                     m_nLevel, m_szSiteName, candidate, meta.fIsFolder, meta.fIsSymlink);
            PIDLIST_RELATIVE current = NULL;
            hr = CreateChildID(component, m_nLevel + 1, 1, 3, meta.fIsFolder, &current);
            if (SUCCEEDED(hr))
            {
                if (next && *next)
                {
                    IShellFolder *child = NULL;
                    hr = BindToObject(current, pbc, IID_PPV_ARGS(&child));
                    if (SUCCEEDED(hr))
                    {
                        PIDLIST_RELATIVE tail = NULL;
                        hr = child->ParseDisplayName(hwnd, pbc, next, pchEaten, &tail, pdwAttributes);
                        if (SUCCEEDED(hr)) { *ppidl = ILCombine(current, tail); ILFree(tail); }
                        child->Release();
                    }
                    ILFree(current);
                }
                else *ppidl = current;
            }
            if (SUCCEEDED(hr)) return hr;
        }
        ProbeLog(L"[PARSE] LIST-FAIL level=%d site='%s' path='%s' name='%s'", m_nLevel, m_szSiteName, m_szRemotePath, component);
        return HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND);
    }
    {
        // 身份解析正常应从 m_recentItems 快照命中（零 I/O）。落到这里说明名字不在
        // 当前视图快照里（例如地址栏输入了更深/更早的路径）——这是一次**同步**远程
        // 列举，会占住调用线程；只在明显偏慢时留证（2026-09-20）。
        ULONGLONG dt = GetTickCount64() - tList;
        if (dt >= 50)
            ProbeLog(L"[PARSE] slow LIST level=%d site='%s' path='%s' name='%s' items=%u elapsedMs=%llu",
                     m_nLevel, m_szSiteName, m_szRemotePath, component, (UINT)items.size(), dt);
    }
    for (int attempt = 0; attempt < 2; ++attempt)
    {
        for (auto const &item : items)
        {
            if (0 != StrCmp(item.szName, component)) continue;
            PIDLIST_RELATIVE current = NULL;
            hr = CreateChildID(component, m_nLevel + 1, 1, 3, item.fIsFolder, &current);
            if (FAILED(hr)) return hr;
            if (next && *next)
            {
                IShellFolder *child = NULL;
                hr = BindToObject(current, pbc, IID_PPV_ARGS(&child));
                if (SUCCEEDED(hr))
                {
                    PIDLIST_RELATIVE tail = NULL;
                    hr = child->ParseDisplayName(hwnd, pbc, next, pchEaten, &tail, pdwAttributes);
                    if (SUCCEEDED(hr)) { *ppidl = ILCombine(current, tail); ILFree(tail); }
                    child->Release();
                }
                ILFree(current);
            }
            else *ppidl = current;
            return hr;
        }
        if (attempt > 0) break;
        // 2026-09-21: 缓存里没有——可能是远端刚建的（磁盘快照最长 24h），也可能
        // 是真没有。同步强制拉一次服务器再找一遍，找不到才报 NOT-FOUND。
        // 这正是 16:14 那次 erf 导航失败（15 项旧快照）的路径。
        std::vector<FTPENTRY> fresh;
        if (!FtpListForceRefresh(m_szSiteName, m_szRemotePath, fresh)) break;
        ProbeLog(L"[PARSE] forced-refresh retry level=%d site='%s' path='%s' name='%s' cached=%u live=%u",
                 m_nLevel, m_szSiteName, m_szRemotePath, component, (UINT)items.size(), (UINT)fresh.size());
        items.swap(fresh);
    }
    // 名字不在列表里也不等于"没有"：列表可能来自磁盘快照/缓存，服务器也可能不把某一项
    // 回给我们（隐藏项、快照过期）。这里再兜一次**有界**的直接 stat（不起 CLI 进程、
    // 1.2 秒上限、每进程 30 秒最多 6 次），命中就按真值建 ID。
    // 用户实测的 erf:A100pt:/mnt/sdb1/zhou/.conda 报 0x80070002 正是从这条漏过去的。
    {
        WCHAR candidate[512];
        FTPENTRY missMeta = {};
        ChildRemotePath(m_szRemotePath, component, candidate, ARRAYSIZE(candidate));
        if (FtpStatProbe(m_szSiteName, candidate, &missMeta))
        {
            ErfProbeLog(L"[PARSE] LIST-MISS -> 直接 stat 命中 site='%s' path='%s' folder=%d link=%d",
                        m_szSiteName, candidate, missMeta.fIsFolder, missMeta.fIsSymlink);
            PIDLIST_RELATIVE current = NULL;
            hr = CreateChildID(component, m_nLevel + 1, 1, 3, missMeta.fIsFolder, &current);
            if (SUCCEEDED(hr))
            {
                if (next && *next)
                {
                    IShellFolder *child = NULL;
                    hr = BindToObject(current, pbc, IID_PPV_ARGS(&child));
                    if (SUCCEEDED(hr))
                    {
                        PIDLIST_RELATIVE tail = NULL;
                        hr = child->ParseDisplayName(hwnd, pbc, next, pchEaten, &tail, pdwAttributes);
                        if (SUCCEEDED(hr)) { *ppidl = ILCombine(current, tail); ILFree(tail); }
                        child->Release();
                    }
                    ILFree(current);
                }
                else *ppidl = current;
            }
            if (SUCCEEDED(hr)) return hr;
        }
    }
    ProbeLog(L"[PARSE] NOT-FOUND level=%d site='%s' path='%s' name='%s' items=%u", m_nLevel, m_szSiteName, m_szRemotePath, component, (UINT)items.size());
    return HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND);
}
catch (...)
{
    // Stack overflow cannot be continued from, but the 466KB-frame
    // root cause is fixed; this guard converts any other escaping
    // fault into a clean failure instead of an Explorer crash.
    return E_FAIL;
}

//  Allows a client to determine the contents of a folder by
//  creating an item identifier enumeration object and returning
//  its IEnumIDList interface. The methods supported by that
//  interface can then be used to enumerate the folder's contents.
HRESULT CFolderViewImplFolder::EnumObjects(HWND /* hwnd */, DWORD grfFlags, IEnumIDList **ppenumIDList)
try
{   // 2026-09-20 stop-the-bleed: no exception may ever escape back into the shell. /EHa lets catch(...) also catch SEH; the fault is logged by the VEH and the call fails cleanly.
    if (!ppenumIDList) return E_POINTER;
    *ppenumIDList = NULL;
    ProbeLog(L"[ENUM] level=%d site='%s' path='%s' flags=0x%X", m_nLevel, m_szSiteName, m_szRemotePath, grfFlags);
    // 缓存 epoch 检查（内部 2 秒限流，只读一个注册表 DWORD）：设置里「清空目录缓存」
    // 后，每个 explorer 进程在下一个枚举活动点丢掉内存缓存并关掉 sqlite 长连接 ——
    // 这是"清缓存不用关 explorer"的 DLL 侧半边（另一边是服务侧 CACHE-CLEAR 清表内容）。
    ErfCacheEpochTick();
    const ULONGLONG tEnum = GetTickCount64();

    // For remote folder children (level >= 1) NEVER block the shell UI thread
    // on a cold listing: a cold 100k-dir directory is a ~5-9MB / multi-second
    // synchronous pipe read (FtpBridgeList inside FtpListCachedAll) that froze
    // Explorer both while browsing large folders and during the delete pre-count
    // ("[BRIDGE] ... bytes=9188907 elapsed=5625"). Instead:
    //   * cache hit  -> materialize the enumerator from memory (fast, as before);
    //   * cache miss -> return an EMPTY enumerator immediately and fill the cache
    //                    in the background (FtpPrefetchQuiet) + SHCNE_UPDATEDIR
    //                    so the view repopulates when the listing is ready. The
    //                    user-measurable tradeoff is a brief blank window while
    //                    browsing a large COLD directory (== the bridge list
    //                    time), in exchange for Instant delete pre-scans.
    std::vector<FTPENTRY> snapshot;
    if (m_nLevel >= 1)
    {
        // Any cold enumeration -- view (flags=0xC0E0 with SHCONTF_ENABLE_ASYNC) or
        // transfer/storage (flags=0x860 with SHCONTF_STORAGE, used by the delete
        // pre-count walk) -- answers EMPTY and fills in the background. Copy does
        // NOT depend on this enumeration (it reads the clipboard's
        // FileGroupDescriptor/FileContents), so the earlier experiment of serving
        // the real children to STORAGE enumerations bought nothing but the
        // multi-second pre-count and the native transfer window (2026-09-06).
        // 先内存、再磁盘快照：磁盘上那一份可能是几秒前刚写的（关窗口之前那次访问留下的），
        // 直接拿来当首屏，用户看到的就是"热目录"，而不是"正在载入…"再重拉一遍。
        // 纯本地文件读（带 8MB 上限保护），仍然绝不在 shell UI 线程上碰网络。
        BOOL haveSnap;
        ULONGLONG snapAgeMs = 0;
        haveSnap = FtpCachePeekAllOrDisk(m_szSiteName, m_szRemotePath, snapshot, &snapAgeMs);
        // 取证：用户报的"只有名称列 / 其他列空"都发生在这一次枚举的冷热边界上。
        // 这行记下：命中来源（内存/磁盘/无）、条目数、快照年龄；紧接着的 [COL] 行
        // 会记下第一屏有多少项还拿不到元数据 —— 两者对齐就能看出是"列表没到"还是"到了但列没刷"。
        ErfProbeLog(L"[ENUM] 枚举 site='%s' path='%s' hit=%d items=%u snapAgeMs=%llu flags=0x%X",
                    m_szSiteName, m_szRemotePath, haveSnap, (UINT)snapshot.size(), snapAgeMs, grfFlags);
        // MRU 记录 + 到点触发静默重验（无变化只续期、有变化才刷视图）。
        FtpMruTouch(m_szSiteName, m_szRemotePath, m_pidl);
        FtpMruPassIfDue();
        // ── wsl 站点：按"加载耗时"决定是否值得缓存（2026-10-03 拍板）──────────
        // 快目录不缓存：每次枚举实时 LIST（2 秒去抖吸收短时重枚举），保持"本地
        // 存储体验"；加载耗时 ≥ WslCacheWorthyMs（默认 1s，注册表可调）的目录
        // 才值得缓存，之后走与远程站点相同的缓存路径（TTL/超龄重验），POSIX
        // 元数据一并进缓存——大目录自然落进两段式。worthy 集合是会话内的；
        // 磁盘上有快照 = 上个会话认定它值得缓存，首屏照常吃 + 超龄重验。
        // 上限 2.5s：发行版冷启动时放弃同步；已有旧快照则保它上屏、由重验刷新。
        if (FtpSiteIsWsl(m_szSiteName) && !FtpWslIsCacheWorthy(m_szSiteName, m_szRemotePath) &&
            (!haveSnap || snapAgeMs > 2000))
        {
            ULONGLONG liveStart = GetTickCount64();
            std::vector<FTPENTRY> live;
            if (FtpListForceRefreshBounded(m_szSiteName, m_szRemotePath, live, 2500))
            {
                ULONGLONG liveElapsed = GetTickCount64() - liveStart;
                snapshot = std::move(live);
                haveSnap = TRUE;
                snapAgeMs = 0;
                if (FtpWslCacheWorthyMs() > 0 && liveElapsed >= FtpWslCacheWorthyMs())
                {
                    FtpWslMarkCacheWorthy(m_szSiteName, m_szRemotePath);
                    ProbeLog(L"[ENUM] wsl cache-worthy site='%s' path='%s' elapsed=%llums",
                             m_szSiteName, m_szRemotePath, liveElapsed);
                }
                ProbeLog(L"[ENUM] wsl live site='%s' path='%s' n=%u elapsed=%llums",
                         m_szSiteName, m_szRemotePath, (UINT)snapshot.size(), liveElapsed);
            }
            else if (!haveSnap)
            {
                ProbeLog(L"[ENUM] wsl live miss site='%s' path='%s' -> fallback placeholder",
                         m_szSiteName, m_szRemotePath);
            }
            else
            {
                ProbeLog(L"[ENUM] wsl live failed, keep snapshot site='%s' path='%s' n=%u ageMs=%llu",
                         m_szSiteName, m_szRemotePath, (UINT)snapshot.size(), snapAgeMs);
            }
        }
        if (!haveSnap)
        {
            // Cold: never touch the network on the shell UI thread.
            // 返回一个「正在载入…」占位条目而不是空目录：慢目录（尤其 FTP）上空目录会
            // 让用户以为没有文件。占位条目的身份是 nLevel = -1（结构标记），属性为 0，
            // 右键/数据对象/解析名一律拒绝；列表到达后重新枚举即消失。
            ProbeLog(L"[ENUM] async-empty miss site='%s' path='%s' -> seed loading placeholder", m_szSiteName, m_szRemotePath);
            FtpPrefetchQuiet(m_szSiteName, m_szRemotePath, m_pidl);
            CFolderViewImplEnumIDList *penumEmpty = new (std::nothrow) CFolderViewImplEnumIDList(grfFlags, m_nLevel + 1, m_szSiteName, m_szRemotePath, this);
            if (!penumEmpty) return E_OUTOFMEMORY;
            {
                std::vector<ITEMDATA> ph(1);
                ph[0].nLevel = ERF_LEVEL_PLACEHOLDER;
                ph[0].fIsFolder = FALSE;
                StringCchCopy(ph[0].szName, ARRAYSIZE(ph[0].szName), PlaceholderName());
                penumEmpty->SeedData(std::move(ph));
            }
            HRESULT hrEmpty = penumEmpty->Initialize();
            if (SUCCEEDED(hrEmpty)) hrEmpty = penumEmpty->QueryInterface(IID_PPV_ARGS(ppenumIDList));
            penumEmpty->Release();
            return hrEmpty;
        }
        if (haveSnap)
        {
            // 2026-09-21: 暖快照也可能很旧（磁盘快照上限可在设置里改，默认 24h）。
            // 先显示旧数据保证不卡，同时后台强制拉一次服务器、到了就通知视图重枚举——
            // F5/重开目录不再是"只刷 UI"。重枚举后快照是新的，不会循环触发。
            // 重验秒数可在设置里改，0 = 关闭自动重验（严格 WinSCP 模式，只靠手动刷新/MRU）。
            ULONGLONG rvMs = FtpCacheRevalidateMs();
            BOOL queuedFull = FALSE;
            if (rvMs && snapAgeMs > rvMs)
            {
                ProbeLog(L"[ENUM] warm-but-stale site='%s' path='%s' n=%u ageMs=%llu -> background revalidate",
                         m_szSiteName, m_szRemotePath, (UINT)snapshot.size(), snapAgeMs);
                FtpPrefetchQuiet(m_szSiteName, m_szRemotePath, m_pidl);
                queuedFull = TRUE;      // 全量预取自带 wsl 第二段，别再起 meta-only 重复跑
            }
            // wsl 第二段（meta-only）：真实条目已上屏，后台静默补 POSIX（到了 patch
            // 内存+磁盘缓存并 UPDATEDIR 一次）。快照已有真值（owner 非空）就零开销。
            if (!queuedFull && FtpSiteIsWsl(m_szSiteName) && FtpSnapshotNeedsPosix(snapshot))
                FtpPrefetchQuiet(m_szSiteName, m_szRemotePath, m_pidl, TRUE);
            // Warm cache: refresh the ParseDisplayName identity snapshot and
            // pre-seed the enumerator so Initialize() does not re-fetch.
            m_recentItems.clear();
            m_recentItems.reserve(snapshot.size());
            std::vector<ITEMDATA> data;
            data.reserve(snapshot.size());
            for (auto const &it : snapshot)
            {
                // 后端二次检查：占位名永远不该出现在真实快照里（它只在冷分支生成、从不入缓存）。
                // 万一将来有人把它漏进来，这里丢弃并留证，绝不让它冒充真实文件。
                if (IsPlaceholderName(it.szName))
                {
                    ProbeLog(L"[PLACEHOLDER] STALE dropped from warm snapshot site='%s' path='%s' name='%s'",
                             m_szSiteName, m_szRemotePath, it.szName);
                    continue;
                }
                m_recentItems.emplace_back(std::wstring(it.szName), it.fIsFolder);
                ITEMDATA item = {};
                item.nLevel = m_nLevel + 1;
                item.dwMode = it.dwMode;
                item.dwMtime = it.dwMtime;
                item.serverOffsetMinutes = it.serverOffsetMinutes;
                item.dwSize = it.dwSize;
                item.dwUid = it.dwUid;
                item.dwGid = it.dwGid;
                item.fIsFolder = it.fIsFolder;
                item.fIsSymlink = it.fIsSymlink;
                StringCchCopy(item.szOwner, ARRAYSIZE(item.szOwner), it.szOwner);
                StringCchCopy(item.szGroup, ARRAYSIZE(item.szGroup), it.szGroup);
                StringCchCopy(item.szName, ARRAYSIZE(item.szName), it.szName);
                data.push_back(item);
            }
            CFolderViewImplEnumIDList *penumWarm = new (std::nothrow) CFolderViewImplEnumIDList(grfFlags, m_nLevel + 1, m_szSiteName, m_szRemotePath, this);
            if (penumWarm)
            {
                penumWarm->SeedData(std::move(data));
                HRESULT hrWarm = penumWarm->Initialize();
                if (SUCCEEDED(hrWarm))
                {
                    hrWarm = penumWarm->QueryInterface(IID_PPV_ARGS(ppenumIDList));
                    ProbeLog(L"[ENUM] prepared(warm-cache) in %llu ms level=%d path='%s' n=%u", GetTickCount64() - tEnum, m_nLevel, m_szRemotePath, (UINT)snapshot.size());
                }
                penumWarm->Release();
                return hrWarm;
            }
            return S_OK; // out-of-memory: empty enumeration, UPDATEDIR will follow
        }
        // NOTE (2026-09-20): 到这里其实不可达 —— `!haveSnap`（占位条目）与
        // `haveSnap`（暖快照）两支都在上面 return 了，而且都是**已播种**的枚举器，
        // 所以 CFolderViewImplEnumIDList::Initialize 对远程目录**从不下发网络 LIST**。
        // 保留这个点只为防回归：将来若有人改回"未播种 + 同步 Initialize"，这里会大声记一条。
        ProbeLog(L"[ENUM] WARN unseeded sync-list reached flags=0x%X path='%s' -> 会阻塞调用线程", grfFlags, m_szRemotePath);
    }
    else
    {
        // Site picker (level 0): enumeration is the local configured-site list
        // built by Initialize(); nothing remote to prefetch.
        m_recentItems.clear();
    }

    CFolderViewImplEnumIDList *penum = new (std::nothrow) CFolderViewImplEnumIDList(grfFlags, m_nLevel + 1, m_szSiteName, m_szRemotePath, this);
    HRESULT hr = penum ? S_OK : E_OUTOFMEMORY;
    if (SUCCEEDED(hr))
        ProbeLog(L"[ENUM] prepared in %llu ms level=%d path='%s'", GetTickCount64() - tEnum, m_nLevel, m_szRemotePath);
    if (SUCCEEDED(hr))
    {
        hr = penum->Initialize();
        if (SUCCEEDED(hr))
        {
            hr = penum->QueryInterface(IID_PPV_ARGS(ppenumIDList));
        }
        penum->Release();
    }
    return hr;
}
catch (...)
{
    // Stack overflow cannot be continued from, but the 466KB-frame
    // root cause is fixed; this guard converts any other escaping
    // fault into a clean failure instead of an Explorer crash.
    return E_FAIL;
}


//  Factory for handlers for the specified item.
HRESULT CFolderViewImplFolder::BindToObject(PCUIDLIST_RELATIVE pidl,
                                            IBindCtx *pbc, REFIID riid, void **ppv)
try
{   // 2026-09-20 stop-the-bleed: no exception may ever escape back into the shell. /EHa lets catch(...) also catch SEH; the fault is logged by the VEH and the call fails cleanly.
    *ppv = NULL;
    const ULONGLONG tNav = GetTickCount64();   // nav timing probe
    // (hot-path probe removed 2026-09-02: fired per navigation, log IO froze Explorer)
    HRESULT hr = _ValidatePidl(pidl);
    if (SUCCEEDED(hr))
    {
        WCHAR name[MAX_PATH];
        hr = _GetName(pidl, name, ARRAYSIZE(name));
        if (SUCCEEDED(hr))
        {
            CFolderViewImplFolder *child = NULL;
            if (m_nLevel == 0)
            {
                // Site picker: bind to the site root (path = site StartPath).
                // 2026-09-24: 用**配置里的规范站点名**（site->name）而不是用户输入的拼写建
                // 子文件夹 —— 否则打 wsl（配置是 WSL）时，PIDL/缓存键/显示名都挂在"wsl"上，
                // 与规范站点两套身份并存，大小写同名站点会互相串。
                const FTPSITE *site = FtpSiteFind(name);
                if (!site) return HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND);
                // fAbsRoot 的站点段 = "服务器绝对根"（地址栏输入了起始路径之外的路径，
                // 见 ParseDisplayName）：这一层的路径基准是 "/"，不是站点配置的 StartPath。
                PCFVITEMID absItem = IsOursItem(pidl);
                ProbeLog(L"[PARSE] site root bind: site='%s' fromServerRoot=%d", name,
                         absItem ? (int)absItem->fAbsRoot : 0);
                PCWSTR rootPath = (absItem && absItem->fAbsRoot) ? L"/" : site->startPath;
                child = new (std::nothrow) CFolderViewImplFolder(1, site->name, rootPath);
                hr = child ? S_OK : E_OUTOFMEMORY;
            }
            else
            {
                WCHAR childPath[512];
                ChildRemotePath(m_szRemotePath, name, childPath, ARRAYSIZE(childPath));
                child = new (std::nothrow) CFolderViewImplFolder(m_nLevel + 1, m_szSiteName, childPath);
                hr = child ? S_OK : E_OUTOFMEMORY;
                // 取证：Explorer 的每文件夹视图状态（bag）是按**绝对 PIDL 的字节**认目录的。
                // 这行把"同一个目录这次用的是哪一份字节"打出来（cb / fIsFolder / fAbsRoot）。
                // 如果同一个 path 出现两种 cb 或两种 fIsFolder，就是"没改过视图却被固定"的现场证据。
                {
                    PCFVITEMID ours = IsOursItem(pidl);
                    ErfProbeLog(L"[BAG] 进入子目录 site='%s' path='%s' name='%s' pidlCb=%u folder=%d absRoot=%d level=%d",
                                m_szSiteName, childPath, name,
                                ours ? (UINT)((const PIDLIST_RELATIVE)pidl)->mkid.cb : 0u,
                                ours ? (int)ours->fIsFolder : -1,
                                ours && m_nLevel == 0 ? (int)ours->fAbsRoot : -1, m_nLevel + 1);
                }
            }
            if (SUCCEEDED(hr))
            {
                PITEMID_CHILD first = ILCloneFirst(pidl);
                hr = first ? S_OK : E_OUTOFMEMORY;
                if (SUCCEEDED(hr))
                {
                    PIDLIST_ABSOLUTE full = ILCombine(m_pidl, first);
                    hr = full ? S_OK : E_OUTOFMEMORY;
                    if (SUCCEEDED(hr))
                    {
                        hr = child->Initialize(full);
                        if (SUCCEEDED(hr))
                        {
                            PCUIDLIST_RELATIVE next = ILNext(pidl);
                            hr = ILIsEmpty(next) ? child->QueryInterface(riid, ppv) : child->BindToObject(next, pbc, riid, ppv);
                        }
                        CoTaskMemFree(full);
                    }
                    ILFree(first);
                }
                child->Release();
            }
        }
    }
    ProbeLog(L"[NAV] BindToObject level=%d elapsed=%llu hr=0x%08X iid1=0x%08X pidl=%p", m_nLevel, GetTickCount64() - tNav, hr, riid.Data1, pidl);
    return hr;
}
catch (...)
{
    // Stack overflow cannot be continued from, but the 466KB-frame
    // root cause is fixed; this guard converts any other escaping
    // fault into a clean failure instead of an Explorer crash.
    return E_FAIL;
}

HRESULT CFolderViewImplFolder::BindToStorage(PCUIDLIST_RELATIVE pidl,
                                             IBindCtx *pbc, REFIID riid, void **ppv)
{
    return BindToObject(pidl, pbc, riid, ppv);
}


//  Helper function to help compare relative IDs.
HRESULT _ILCompareRelIDs(IShellFolder *psfParent, PCUIDLIST_RELATIVE pidl1, PCUIDLIST_RELATIVE pidl2,
                         LPARAM lParam)
{
    HRESULT hr;
    PCUIDLIST_RELATIVE pidlRel1 = ILNext(pidl1);
    PCUIDLIST_RELATIVE pidlRel2 = ILNext(pidl2);

    if (ILIsEmpty(pidlRel1))
    {
        if (ILIsEmpty(pidlRel2))
        {
            hr = ResultFromShort(0);  // Both empty
        }
        else
        {
            hr = ResultFromShort(-1);   // 1 is empty, 2 is not.
        }
    }
    else
    {
        if (ILIsEmpty(pidlRel2))
        {
            hr = ResultFromShort(1);  // 2 is empty, 1 is not
        }
        else
        {
            // pidlRel1 and pidlRel2 point to something, so:
            //  (1) Bind to the next level of the IShellFolder
            //  (2) Call its CompareIDs to let it compare the rest of IDs.
            PIDLIST_RELATIVE pidlNext = ILCloneFirst(pidl1);    // pidl2 would work as well
            hr = pidlNext ? S_OK : E_OUTOFMEMORY;
            if (pidlNext)
            {
                IShellFolder *psfNext;
                hr = psfParent->BindToObject(pidlNext, NULL, IID_PPV_ARGS(&psfNext));
                if (SUCCEEDED(hr))
                {
                    // We do not want to pass the lParam is IShellFolder2 isn't supported.
                    // Although it isn't important for this example it shoud be considered
                    // if you are implementing this for other situations.
                    IShellFolder2 *psf2;
                    if (SUCCEEDED(psfNext->QueryInterface(&psf2)))
                    {
                        psf2->Release();  // We can use the lParam
                    }
                    else
                    {
                        lParam = 0;       // We can't use the lParam
                    }

                    // Also, the column mask will not be relevant and should never be passed.
                    hr = psfNext->CompareIDs((lParam & ~SHCIDS_COLUMNMASK), pidlRel1, pidlRel2);
                    psfNext->Release();
                }
                CoTaskMemFree(pidlNext);
            }
        }
    }
    return hr;
}

//  Called to determine the equivalence and/or sort order of two idlists.
HRESULT CFolderViewImplFolder::CompareIDs(LPARAM lParam, PCUIDLIST_RELATIVE pidl1, PCUIDLIST_RELATIVE pidl2)
{
    HRESULT hr;
    if (lParam & (SHCIDS_CANONICALONLY | SHCIDS_ALLFIELDS))
    {
        // First do a "canonical" comparison, meaning that we compare with the intent to determine item
        // identity as quickly as possible.  The sort order is arbitrary but it must be consistent.
        PWSTR psz1;
        hr = _GetName(pidl1, &psz1);
        if (SUCCEEDED(hr))
        {
            PWSTR psz2;
            hr = _GetName(pidl2, &psz2);
            if (SUCCEEDED(hr))
            {
                hr = ResultFromShort(StrCmp(psz1, psz2));
                CoTaskMemFree(psz2);
            }
            CoTaskMemFree(psz1);
        }

        // If we've been asked to do an all-fields comparison, test for any other fields that
        // may be different in an item that shares the same identity.  For example if the item
        // represents a file, the identity may be just the filename but the other fields contained
        // in the idlist may be file size and file modified date, and those may change over time.
        // In our example let's say that "level" is the data that could be different on the same item.
        if ((ResultFromShort(0) == hr) && (lParam & SHCIDS_ALLFIELDS))
        {
            int cLevel1 = 0, cLevel2 = 0;
            hr = _GetLevel(pidl1, &cLevel1);
            if (SUCCEEDED(hr))
            {
                hr = _GetLevel(pidl2, &cLevel2);
                if (SUCCEEDED(hr))
                {
                    hr = ResultFromShort(cLevel1 - cLevel2);
                }
            }
        }
    }
    else
    {
        // Compare child ids by column data (lParam & SHCIDS_COLUMNMASK).
        // 列号先经 SemanticColumn 翻译成"语义属性号"（站点可自定义显示顺序）：
        // level >=1 的语义号 0=名称 1=类型 2=大小 3=修改时间 4=权限 5=所有者
        // 6=所有者ID 7=组 8=组ID；level 0（连接选择器）列固定：0=名称 1=主机
        // 2=协议 3=端口 4=用户 5=起始路径。
        WCHAR name1[MAX_PATH] = {}, name2[MAX_PATH] = {};
        if (FAILED(_GetName(pidl1, name1, ARRAYSIZE(name1))) ||
            FAILED(_GetName(pidl2, name2, ARRAYSIZE(name2))))
        {
            return E_INVALIDARG;
        }

        int cmp = 0;
        if (m_nLevel == 0)
        {
            const FTPSITE *s1 = FtpSiteFind(name1), *s2 = FtpSiteFind(name2);
            switch (lParam & SHCIDS_COLUMNMASK)
            {
            case 0: // Name
                cmp = StrCmpLogicalW(name1, name2);
                break;
            case 1: // Host
                cmp = StrCmpLogicalW(s1 ? s1->host : L"", s2 ? s2->host : L"");
                if (!cmp) cmp = StrCmpLogicalW(name1, name2);
                break;
            case 2: // Protocol
                cmp = StrCmpLogicalW(s1 ? s1->type : L"", s2 ? s2->type : L"");
                if (!cmp) cmp = StrCmpLogicalW(name1, name2);
                break;
            case 3: // Port
            {
                int p1 = s1 ? s1->port : 0, p2 = s2 ? s2->port : 0;
                if (p1 != p2) cmp = (p1 < p2) ? -1 : 1;
                else cmp = StrCmpLogicalW(name1, name2);
                break;
            }
            case 4: // User
                cmp = StrCmpLogicalW(s1 ? s1->user : L"", s2 ? s2->user : L"");
                if (!cmp) cmp = StrCmpLogicalW(name1, name2);
                break;
            case 5: // Start Path
                cmp = StrCmpLogicalW(s1 ? s1->startPath : L"", s2 ? s2->startPath : L"");
                if (!cmp) cmp = StrCmpLogicalW(name1, name2);
                break;
            default:
                cmp = StrCmpLogicalW(name1, name2);
                break;
            }
        }
        else
        {
            // Folders always sort before files (Windows convention, independent of
            // the sort direction Explorer applies).
            ITEMDATA m1 = {}, m2 = {};
            GetItemMeta(m_szSiteName, m_szRemotePath, name1, &m1);
            GetItemMeta(m_szSiteName, m_szRemotePath, name2, &m2);
            if (m1.fIsFolder != m2.fIsFolder)
            {
                return ResultFromShort(m1.fIsFolder ? -1 : 1);
            }

            switch (SemanticColumn((UINT)(lParam & SHCIDS_COLUMNMASK)))
            {
            case 0: // 名称 -- natural (number-aware) order.
                cmp = StrCmpLogicalW(name1, name2);
                break;
            case 1: // 类型 -- friendly type name, tie-break by name.
            {
                WCHAR t1[128] = {}, t2[128] = {};
                GetFriendlyType(name1, m1.fIsFolder, t1, ARRAYSIZE(t1));
                GetFriendlyType(name2, m2.fIsFolder, t2, ARRAYSIZE(t2));
                cmp = StrCmpLogicalW(t1, t2);
                if (!cmp) cmp = StrCmpLogicalW(name1, name2);
                break;
            }
            case 2: // 大小.
                if (m1.dwSize != m2.dwSize)
                    cmp = (m1.dwSize < m2.dwSize) ? -1 : 1;
                else
                    cmp = StrCmpLogicalW(name1, name2);
                break;
            case 3: // 修改时间.
                if (m1.dwMtime != m2.dwMtime)
                    cmp = (m1.dwMtime < m2.dwMtime) ? -1 : 1;
                else
                    cmp = StrCmpLogicalW(name1, name2);
                break;
            case 4: // 权限 (Linux mode string).
            {
                WCHAR p1[16] = {}, p2[16] = {};
                FormatMode(m1.dwMode, m1.fIsFolder, m1.fIsSymlink, p1, ARRAYSIZE(p1));
                FormatMode(m2.dwMode, m2.fIsFolder, m2.fIsSymlink, p2, ARRAYSIZE(p2));
                cmp = StrCmpW(p1, p2);
                if (!cmp) cmp = StrCmpLogicalW(name1, name2);
                break;
            }
            case 5: // 所有者.
                cmp = StrCmpLogicalW(m1.szOwner, m2.szOwner);
                if (!cmp) cmp = StrCmpLogicalW(name1, name2);
                break;
            case 6: // 所有者 ID.
                if (m1.dwUid != m2.dwUid)
                    cmp = (m1.dwUid < m2.dwUid) ? -1 : 1;
                else
                    cmp = StrCmpLogicalW(name1, name2);
                break;
            case 7: // 组.
                cmp = StrCmpLogicalW(m1.szGroup, m2.szGroup);
                if (!cmp) cmp = StrCmpLogicalW(name1, name2);
                break;
            case 8: // 组 ID.
                if (m1.dwGid != m2.dwGid)
                    cmp = (m1.dwGid < m2.dwGid) ? -1 : 1;
                else
                    cmp = StrCmpLogicalW(name1, name2);
                break;
            default:
                cmp = StrCmpLogicalW(name1, name2);
                break;
            }
        }
        hr = ResultFromShort(cmp);
    }

    if (ResultFromShort(0) == hr)
    {
        // Continue on by binding to the next level.
        hr = _ILCompareRelIDs(this, pidl1, pidl2, lParam);
    }
    return hr;
}

// Folder-background drop target (P0-3): powers Ctrl+V and drag-drop uploads.
// It funnels into the SAME upload pipeline as the background-menu paste
// (PasteDataObjectToFolder) — one implementation per function.
class CFolderDropTarget : public IDropTarget
{
public:
    CFolderDropTarget(PCWSTR site, PCWSTR folder, PIDLIST_ABSOLUTE pidl)
        : m_cRef(1), m_site(site), m_folder(folder), m_pidl(pidl ? ILCloneFull(pidl) : NULL), m_fHdrop(false)
    { DllAddRef(); }
    ~CFolderDropTarget() { if (m_pidl) ILFree(m_pidl); DllRelease(); }

    HRESULT QueryInterface(REFIID riid, void **ppv)
    {
        static const QITAB q[] = { QITABENT(CFolderDropTarget, IDropTarget), {0} };
        return QISearch(this, q, riid, ppv);
    }
    ULONG AddRef() { return InterlockedIncrement(&m_cRef); }
    ULONG Release() { long n = InterlockedDecrement(&m_cRef); if (!n) delete this; return n; }

    IFACEMETHODIMP DragEnter(IDataObject *pdo, DWORD, POINTL, DWORD *pdwEffect)
    { m_fHdrop = HasHdrop(pdo); *pdwEffect = m_fHdrop ? DROPEFFECT_COPY : DROPEFFECT_NONE; return S_OK; }
    IFACEMETHODIMP DragOver(DWORD, POINTL, DWORD *pdwEffect)
    { *pdwEffect = m_fHdrop ? DROPEFFECT_COPY : DROPEFFECT_NONE; return S_OK; }
    IFACEMETHODIMP DragLeave() { return S_OK; }
    IFACEMETHODIMP Drop(IDataObject *pdo, DWORD, POINTL, DWORD *pdwEffect)
    {
        ProbeLog(L"[PASTE] droptarget-Drop site='%s' folder='%s'", m_site.c_str(), m_folder.c_str());
        PasteDataObjectToFolder(NULL, m_site.c_str(), m_folder.c_str(), pdo, m_pidl);
        *pdwEffect = DROPEFFECT_COPY;
        return S_OK;
    }

private:
    static bool HasHdrop(IDataObject *pdo)
    {
        FORMATETC fmt = { CF_HDROP, NULL, DVASPECT_CONTENT, -1, TYMED_HGLOBAL };
        return pdo && pdo->QueryGetData(&fmt) == S_OK;
    }
    long m_cRef;
    std::wstring m_site, m_folder;
    PIDLIST_ABSOLUTE m_pidl;
    bool m_fHdrop;
};

// Explorer's native Delete command bar button uses IFileOperation rather than
// the selected item's IContextMenu.  A virtual folder receives this request
// through CreateViewObject(IID_ITransferSource).  Returning E_NOINTERFACE here
// is exactly what produced the post-confirmation 0x80004002 failure.
//
// ERF has no Recycle Bin namespace.  Consequently both RecycleItem and
// RemoveItem are deliberately mapped to the already-established remote
// permanent-delete operation.  Explorer owns the one native confirmation;
// this bridge must not show a second dialog.
class CFolderTransferSource : public ITransferSource
{
public:
    CFolderTransferSource(PCWSTR site, PCWSTR folder, PCIDLIST_ABSOLUTE viewPidl)
        : m_cRef(1), m_pidl(viewPidl ? ILCloneFull(viewPidl) : NULL), m_cookie(0)
    {
        StringCchCopy(m_site, ARRAYSIZE(m_site), site ? site : L"");
        StringCchCopy(m_folder, ARRAYSIZE(m_folder), folder ? folder : L"/");
        // 一个视图 = 一个批次：本次复制的所有文件在传输队列里归一组，取消也只取消这一批。
        static volatile LONG s_seq = 0;
        StringCchPrintfW(m_batchId, ARRAYSIZE(m_batchId), L"ts-%u-%llu-%ld",
                         (unsigned)GetCurrentProcessId(), GetTickCount64(), InterlockedIncrement(&s_seq));
        ProbeLog(L"[XFER] CFolderTransferSource site='%s' folder='%s' batch='%s'", m_site, m_folder, m_batchId);
        DllAddRef();
    }
    ~CFolderTransferSource()
    {
        if (m_pidl) ILFree(m_pidl);
        DllRelease();
    }

    IFACEMETHODIMP QueryInterface(REFIID riid, void **ppv)
    {
        static const QITAB q[] = { QITABENT(CFolderTransferSource, ITransferSource), { 0 } };
        return QISearch(this, q, riid, ppv);
    }
    IFACEMETHODIMP_(ULONG) AddRef() { return InterlockedIncrement(&m_cRef); }
    IFACEMETHODIMP_(ULONG) Release()
    {
        long c = InterlockedDecrement(&m_cRef);
        if (!c) delete this;
        return c;
    }

    IFACEMETHODIMP Advise(ITransferAdviseSink *, DWORD *pdwCookie)
    {
        if (!pdwCookie) return E_POINTER;
        *pdwCookie = ++m_cookie;
        ProbeLog(L"[XFER] Advise site='%s' folder='%s' cookie=%lu", m_site, m_folder, *pdwCookie);
        return S_OK;
    }
    IFACEMETHODIMP Unadvise(DWORD dwCookie)
    {
        ProbeLog(L"[XFER] Unadvise site='%s' folder='%s' cookie=%lu", m_site, m_folder, dwCookie);
        return S_OK;
    }
    IFACEMETHODIMP SetProperties(IPropertyChangeArray *) { return E_NOTIMPL; }
    IFACEMETHODIMP OpenItem(IShellItem *psi, TRANSFER_SOURCE_FLAGS flags, REFIID riid, void **ppv)
    {
        if (!ppv) return E_POINTER;
        *ppv = NULL;
        if (!psi) return E_INVALIDARG;

        // 取该项的名字/类型：与文件夹同一套 PIDL 布局（见 IsOursItem/FVITEMID）。
        PIDLIST_ABSOLUTE abs = NULL;
        HRESULT hr = SHGetIDListFromObject(psi, &abs);
        if (FAILED(hr) || !abs) return FAILED(hr) ? hr : E_FAIL;
        PCUIDLIST_RELATIVE last = ILFindLastID(abs);
        PCFVITEMID item = IsOursItem(last);
        WCHAR name[MAX_PATH] = {};
        BOOL isFolder = FALSE;
        if (item)
        {
            StringCchCopyW(name, ARRAYSIZE(name), item->szName);
            isFolder = item->fIsFolder;
        }
        ILFree(abs);
        if (!item || !name[0])
        {
            ProbeLog(L"[XFER] OpenItem: 不是我们的子项 site='%s' folder='%s' riid=%08X", m_site, m_folder, riid.Data1);
            return E_INVALIDARG;
        }

        std::wstring full = m_folder;
        if (full.empty() || full[full.size() - 1] != L'/') full += L'/';
        full += name;

        // 大小/时间：优先用父目录缓存；缓存没有就同步列一次 —— OpenItem 跑在 Shell 的
        // 复制**工作线程**上，允许阻塞（这正是"重活别占 UI 线程"的落点）。
        ULONGLONG size = 0;
        DWORD mtime = 0;
        FTPENTRY found;
        if (FtpCacheFindOne(m_site, m_folder, name, &found)) { size = found.dwSize; mtime = found.dwMtime; }
        else
        {
            std::vector<FTPENTRY> entries;
            if (FtpListCachedAll(m_site, m_folder, entries))
                for (auto const &e : entries)
                    if (0 == StrCmp(e.szName, name)) { size = e.dwSize; mtime = e.dwMtime; break; }
        }

        ProbeLog(L"[XFER] OpenItem tid=%lu site='%s' remote='%s' size=%llu folder=%d riid=%08X flags=0x%08X batch='%s'",
                 GetCurrentThreadId(), m_site, full.c_str(), size, (int)isFolder, riid.Data1, (unsigned)flags, m_batchId);

        // 复制引擎**先**要 IShellItemResources（属性/大小/时间/资源），之后才要 IStream。
        // 实测它第一个要的就是 {ff5693be-...}；不实现就直接 E_NOINTERFACE
        // （用户看到的"0x80004002 不支持的接口"）。
        if (IsEqualIID(riid, ERF_IID_IShellItemResources))
        {
            DWORD mode = ErfShellResourceMode();
            if (mode == 2)
            {
                ProbeLog(L"[XFER] OpenItem(resources) mode=2 -> S_FALSE (表示没有资源)");
                return S_FALSE;   // *ppv 已是 NULL
            }
            if (mode == 3)
            {
                ProbeLog(L"[XFER] OpenItem(resources) mode=3 -> E_NOTIMPL");
                return E_NOTIMPL;
            }
            const GUID &resGuid = (mode == 1) ? GUID_NULL : ERF_GUID_DataResource;
            ProbeLog(L"[XFER] OpenItem(resources) mode=%u guidType=%08X", (unsigned)mode, resGuid.Data1);
            CRemoteItemResources *res = new (std::nothrow) CRemoteItemResources(
                m_site, full.c_str(), name, size, isFolder, mtime, m_batchId, resGuid);
            if (!res) return E_OUTOFMEMORY;
            hr = res->QueryInterface(riid, ppv);
            res->Release();
            if (FAILED(hr)) ProbeLog(L"[XFER] OpenItem(resources) QI failed hr=0x%08X", hr);
            return hr;
        }

        // 目录只提供资源信息，不提供内容流（递归由 EnterFolder + 逐项 OpenItem 完成）。
        if (isFolder) return E_NOINTERFACE;

        CRemoteStream *stream = new (std::nothrow) CRemoteStream(m_site, full.c_str(), size, m_batchId);
        if (!stream) return E_OUTOFMEMORY;
        hr = stream->QueryInterface(riid, ppv);
        stream->Release();
        if (FAILED(hr))
            ProbeLog(L"[XFER] OpenItem QI failed riid=%08X hr=0x%08X", riid.Data1, hr);
        return hr;
    }
    IFACEMETHODIMP MoveItem(IShellItem *, IShellItem *, LPCWSTR, TRANSFER_SOURCE_FLAGS, IShellItem **) { return E_NOTIMPL; }
    IFACEMETHODIMP RecycleItem(IShellItem *psiSource, IShellItem *, TRANSFER_SOURCE_FLAGS flags, IShellItem **ppsiNewDest)
    {
        if (ppsiNewDest) *ppsiNewDest = NULL;
        ProbeLog(L"[XFER] RecycleItem -> remote permanent delete site='%s' folder='%s' flags=0x%08X", m_site, m_folder, flags);
        return DeleteRemoteShellItem(psiSource, m_pidl, flags);
    }
    IFACEMETHODIMP RemoveItem(IShellItem *psiSource, TRANSFER_SOURCE_FLAGS flags)
    {
        ProbeLog(L"[XFER] RemoveItem site='%s' folder='%s' flags=0x%08X", m_site, m_folder, flags);
        return DeleteRemoteShellItem(psiSource, m_pidl, flags);
    }
    IFACEMETHODIMP RenameItem(IShellItem *, LPCWSTR, TRANSFER_SOURCE_FLAGS, IShellItem **) { return E_NOTIMPL; }
    IFACEMETHODIMP LinkItem(IShellItem *, IShellItem *, LPCWSTR, TRANSFER_SOURCE_FLAGS, IShellItem **) { return E_NOTIMPL; }
    IFACEMETHODIMP ApplyPropertiesToItem(IShellItem *, IShellItem **) { return E_NOTIMPL; }
    IFACEMETHODIMP GetDefaultDestinationName(IShellItem *, IShellItem *, LPWSTR *) { return E_NOTIMPL; }
    IFACEMETHODIMP EnterFolder(IShellItem *) { return S_OK; }
    IFACEMETHODIMP LeaveFolder(IShellItem *) { return S_OK; }

private:
    long m_cRef;
    WCHAR m_site[64] = {};
    WCHAR m_folder[512] = {};
    WCHAR m_batchId[64] = {};   // 一个视图 = 一个传输批次（队列分组 / 取消）
    PIDLIST_ABSOLUTE m_pidl;
    DWORD m_cookie;
};

//  Called by the Shell to create the View Object and return it.
static FOLDERLOGICALVIEWMODE ReadDefaultViewMode();   // 定义在文件后面，这里要用

HRESULT CFolderViewImplFolder::CreateViewObject(HWND hwnd, REFIID riid, void **ppv)
try
{   // 2026-09-20 stop-the-bleed: no exception may ever escape back into the shell. /EHa lets catch(...) also catch SEH; the fault is logged by the VEH and the call fails cleanly.
    *ppv = NULL;
    ProbeLog(L"[SAMPLE] CreateViewObject riid=%08X-%04X-%04X-%02X%02X-%02X%02X%02X%02X%02X%02X level=%d", riid.Data1, riid.Data2, riid.Data3, riid.Data4[0], riid.Data4[1], riid.Data4[2], riid.Data4[3], riid.Data4[4], riid.Data4[5], riid.Data4[6], riid.Data4[7], m_nLevel);

    HRESULT hr = E_NOINTERFACE;
    if (riid == IID_IDropTarget)
    {
        // P0-3: Ctrl+V and drag-drop paste into the current remote directory,
        // sharing the background-menu upload pipeline. The site picker
        // (level 0) has nothing to paste into.
        if (m_nLevel >= 1)
        {
            CFolderDropTarget *pdt = new (std::nothrow) CFolderDropTarget(m_szSiteName, m_szRemotePath, m_pidl);
            hr = pdt ? S_OK : E_OUTOFMEMORY;
            if (SUCCEEDED(hr))
            {
                hr = pdt->QueryInterface(riid, ppv);
                pdt->Release();
            }
        }
    }
    else if (riid == IID_ITransferSource)
    {
        // IFileOperation asks the *containing folder* for this interface when
        // the user clicks Explorer's native Delete command.  It is unrelated
        // to IContextMenu, hence canonical verb logging never appeared for
        // the failing command-bar path.
        if (m_nLevel >= 1)
        {
            CFolderTransferSource *pts = new (std::nothrow)
                CFolderTransferSource(m_szSiteName, m_szRemotePath, m_pidl);
            hr = pts ? S_OK : E_OUTOFMEMORY;
            if (SUCCEEDED(hr))
            {
                hr = pts->QueryInterface(riid, ppv);
                pts->Release();
            }
            ProbeLog(L"[XFER] CreateViewObject ITransferSource site='%s' folder='%s' hr=0x%08X",
                     m_szSiteName, m_szRemotePath, hr);
        }
    }
    else if (riid == IID_IShellView)
    {
        SFV_CREATE csfv = { sizeof(csfv), 0 };
        hr = QueryInterface(IID_PPV_ARGS(&csfv.pshf));
        if (SUCCEEDED(hr))
        {
            // Add our callback to the SFV_CREATE.  This is optional.  We
            // are adding it so we can enable searching within our
            // namespace.
            hr = CFolderViewCB_CreateInstance(IID_PPV_ARGS(&csfv.psfvcb));
            // 取证：一次"建视图"对应一次用户可见的目录打开。紧接着有没有出现
            // [VIEW] GetViewMode 被问到，就是"这个文件夹有没有已存在的 bag"的判据 ——
            // 用户报的"没改过视图却被固定成非详细信息视图"，第一次打开就落到旧 bag，
            // 只能靠这条区分。（2026-10-17）
            ErfProbeLog(L"[VIEW] 建视图 site='%s' path='%s' level=%d hwnd=%p cb=%p hr=0x%08X",
                        m_szSiteName, m_szRemotePath, m_nLevel, hwnd, csfv.psfvcb, hr);
            if (SUCCEEDED(hr))
            {
                hr = SHCreateShellFolderView(&csfv, (IShellView**)ppv);
                csfv.psfvcb->Release();
                // 视图状态必须由我们**主动设**，不能只等 Explorer 来问：主机实测一个会话里
                // 建视图 26 次，GetViewMode 只被问到 1 次 —— 其余全用注册表 BagMRU/Bags 里
                // 那份历史状态恢复，所以"没改过视图却被钉成非详细信息 + (未指定)分组"清不掉、
                // 重装也没用（那三样都碰不到 Explorer 的 bag）。产品口径是"默认详细信息、
                // 不分组"，就在这里落定。代价：用户手工改的单个文件夹视图不会保留。
                if (SUCCEEDED(hr) && ppv && *ppv)
                {
                    IFolderView2 *pv2 = NULL;
                    if (SUCCEEDED(((IShellView *)*ppv)->QueryInterface(IID_PPV_ARGS(&pv2))))
                    {
                        // 本 SDK 里这套能力叫 SetViewModeAndIconSize（IFolderView 上没有 SetViewMode）；
                        // 图标尺寸传 -1 = 不改。分组仍由 GetGroupByProperty 回答"无"来管。
                        // FLVM_（逻辑，IFolderViewSettings 用的）与 FVM_（物理，SetViewModeAndIconSize
                        // 用的）**编号完全不同**：FLVM_DETAILS=1 而 FVM_ICON=1、FVM_DETAILS=4。
                        // 直接把 FLVM 当 FVM 传，结果就是"所有目录变成图标视图"（2026-10-19 实测）。
                        // 这套 SDK 里没有 IFolderView2::SetLogicalViewMode，只能显式映射。
                        // 按**名字**映射，不用数组：这套 SDK 里 FLVM 的实际顺序是
                        // DETAILS=1, TILES=2, ICONS=3, LIST=4, CONTENT=5（我第一版按
                        // ICONS=2/LIST=3/TILES=4 猜着写表，正好又错一次）。
                        FOLDERLOGICALVIEWMODE lm = ReadDefaultViewMode();
                        FOLDERVIEWMODE fm;
                        switch (lm)
                        {
                            case FLVM_TILES:   fm = FVM_TILE;     break;
                            case FLVM_ICONS:   fm = FVM_ICON;     break;
                            case FLVM_LIST:    fm = FVM_LIST;     break;
                            case FLVM_CONTENT: fm = FVM_CONTENT;  break;
                            case FLVM_DETAILS:
                            default:           fm = FVM_DETAILS;  break;
                        }
                        HRESULT hrView = pv2->SetViewModeAndIconSize(fm, -1);   // -1 = 不改图标尺寸
                        ErfProbeLog(L"[VIEW] 已主动设视图 logical=%d -> physical=%d hr=0x%08X path='%s'",
                                    (int)lm, (int)fm, hrView, m_szRemotePath);
                        pv2->Release();
                    }
                }
            }
            csfv.pshf->Release();
        }
    }
    else if (riid == IID_ICategoryProvider)
    {
        CFolderViewImplCategoryProvider* pCatProvider = new (std::nothrow) CFolderViewImplCategoryProvider(this);
        hr = pCatProvider ? S_OK : E_OUTOFMEMORY;
        if (SUCCEEDED(hr))
        {
            hr = pCatProvider->QueryInterface(riid, ppv);
            pCatProvider->Release();
        }
    }
    else if (riid == IID_IContextMenu)
    {
        // Background context menu for the folder itself: wrap the system default
        // menu (View/Sort/Refresh/Paste) and append our folder commands
        // (show hidden files, copy current path, new folder, paste files, custom).
        DEFCONTEXTMENU dcm = { hwnd, NULL, m_pidl, static_cast<IShellFolder2 *>(this), 0, NULL, NULL, 0, NULL };
        IContextMenu *pDef = NULL;
        {
            UiFetchSuppressGuard suppressProbe;   // see the selection-menu branch below
            hr = SHCreateDefaultContextMenu(&dcm, IID_PPV_ARGS(&pDef));
        }
        if (SUCCEEDED(hr))
        {
            hr = CFolderViewImplBgMenu_Create(pDef, m_pidl, m_nLevel, riid, ppv);
            pDef->Release();
        }
    }
    else if (riid == IID_IExplorerCommandProvider)
    {
        CFolderViewCommandProvider *pProvider = new (std::nothrow) CFolderViewCommandProvider();
        hr = pProvider ? S_OK : E_OUTOFMEMORY;
        if (SUCCEEDED(hr))
        {
            hr = pProvider->QueryInterface(riid, ppv);
            pProvider->Release();
        }
    }
    return hr;
}
catch (...)
{
    // Stack overflow cannot be continued from, but the 466KB-frame
    // root cause is fixed; this guard converts any other escaping
    // fault into a clean failure instead of an Explorer crash.
    return E_FAIL;
}

//  Retrieves the attributes of one or more file objects or subfolders.
HRESULT CFolderViewImplFolder::GetAttributesOf(UINT cidl, PCUITEMID_CHILD_ARRAY apidl, ULONG *rgfInOut)
try
{   // 2026-09-20 stop-the-bleed: no exception may ever escape back into the shell. /EHa lets catch(...) also catch SEH; the fault is logged by the VEH and the call fails cleanly.
    // If SFGAO_FILESYSTEM is returned, GetDisplayNameOf(SHGDN_FORPARSING) on that item MUST
    // return a filesystem path.
    if (!rgfInOut || !apidl || cidl == 0) return E_INVALIDARG;

    DWORD requested = *rgfInOut;
    DWORD common = requested;
    for (UINT i = 0; i < cidl; i++)
    {
        BOOL fIsFolder = FALSE;
        HRESULT hr = _GetFolderness(apidl[i], &fIsFolder);
        if (FAILED(hr)) return hr;

        DWORD attrs = SFGAO_CANRENAME | SFGAO_CANDELETE | SFGAO_HASPROPSHEET;
        // 占位条目没有任何可操作性：属性全 0 → 不可重命名/删除/复制/拖动，右键菜单也不会
        // 为它出现。它是"加载中"的视觉提示，不是文件。
        {
            WCHAR phName[MAX_PATH] = {};
            if (SUCCEEDED(_GetName(apidl[i], phName, ARRAYSIZE(phName))) && IsPlaceholderName(phName))
            {
                *rgfInOut = 0;
                return S_OK;
            }
        }
        // Stage 1 (2026-09-12): advertise COPY only, on real items (not the
        // site picker). MOVE/LINK follow once Copy is verified end-to-end —
        // the previous one-shot attempt to add COPY+MOVE+LINK together broke
        // every level-1 view.
        if (m_nLevel >= 1) attrs |= SFGAO_CANCOPY;
        // 2026-09-06: SFGAO_BROWSABLE REMOVED (regression from 1e63bd3). The
        // 2026-08-22 finding (RESEARCH_LOG) proved it makes Explorer request
        // PRIVATE view interfaces (93F81976 etc.) via CreateViewObject instead
        // of the standard DefView path, breaking double-click navigation
        // (needs two double-clicks / intermittent). FOLDER|HASSUBFOLDER is
        // sufficient for the shell to treat items as navigable containers.
        if (fIsFolder) attrs |= SFGAO_FOLDER | SFGAO_HASSUBFOLDER;

        // Unix dotfiles are semantic metadata. Explorer owns both the visibility
        // toggle and the translucent icon through SFGAO_HIDDEN.
        WCHAR name[MAX_PATH] = {};
        hr = _GetName(apidl[i], name, ARRAYSIZE(name));
        if (FAILED(hr)) return hr;
        if (name[0] == L'.') attrs |= SFGAO_HIDDEN;
        common &= attrs;
    }
    *rgfInOut = common;
    return S_OK;
}
catch (...)
{
    // Stack overflow cannot be continued from, but the 466KB-frame
    // root cause is fixed; this guard converts any other escaping
    // fault into a clean failure instead of an Explorer crash.
    return E_FAIL;
}

//  Retrieves an OLE interface that can be used to carry out
//  actions on the specified file objects or folders.
HRESULT CFolderViewImplFolder::GetUIObjectOf(HWND hwnd, UINT cidl, PCUITEMID_CHILD_ARRAY apidl,
                                             REFIID riid, UINT * /* prgfInOut */, void **ppv)
try
{   // 2026-09-20 stop-the-bleed: no exception may ever escape back into the shell. /EHa lets catch(...) also catch SEH; the fault is logged by the VEH and the call fails cleanly.
    *ppv = NULL;
    HRESULT hr;

    ProbeLog(L"[DIAG] GetUIObjectOf riid=%08X-%04X-%04X-%02X%02X-%02X%02X%02X%02X%02X%02X cidl=%u level=%d",
             riid.Data1, riid.Data2, riid.Data3, riid.Data4[0], riid.Data4[1], riid.Data4[2], riid.Data4[3],
             riid.Data4[4], riid.Data4[5], riid.Data4[6], riid.Data4[7], cidl, m_nLevel);

    if (riid == IID_IContextMenu)
    {
        // 占位条目不可操作：右键菜单、数据对象（复制/拖动）、属性页一律不给。
        // 属性层已返回 0（不可重命名/删除），这里是第二道闸。
        for (UINT i = 0; i < cidl; i++)
        {
            WCHAR phName[MAX_PATH] = {};
            if (SUCCEEDED(_GetName(apidl[i], phName, ARRAYSIZE(phName))) && IsPlaceholderName(phName))
            {
                ProbeLog(L"[PLACEHOLDER] GetUIObjectOf refused (context menu) cidl=%u", cidl);
                return E_INVALIDARG;
            }
        }
        // Probe (2026-09-02 freeze hunt): does the hang sit inside
        // SHCreateDefaultContextMenu or after it?
        ProbeLog(L"[MENU] GetUIObjectOf IContextMenu cidl=%u level=%d enter", cidl, m_nLevel);
        DEFCONTEXTMENU const dcm = { hwnd, NULL, m_pidl, static_cast<IShellFolder2 *>(this),
                               cidl, apidl, NULL, 0, NULL };
        {
            // While the shell builds the default menu it probes this folder for
            // an IDataObject (GetUIObjectOf(IID_IDataObject), nested inside this
            // call). Any data object handed out here must NEVER start a
            // synchronous pipe fetch later, because the shell may call GetData on
            // it long after this call returned — that is the multi-second
            // "转圈圈" before the Delete / Properties / right-click UI appears.
            UiFetchSuppressGuard suppressProbe;
            hr = SHCreateDefaultContextMenu(&dcm, riid, ppv);
        }
        ProbeLog(L"[MENU] GetUIObjectOf IContextMenu exit hr=0x%08X", hr);
    }
    else if (riid == IID_IExtractIconW)
    {
        IDefaultExtractIconInit *pdxi;
        IExtractIconW *pex = NULL;    // 文件走"按扩展名现取"时用的对象
        hr = SHCreateDefaultExtractIcon(IID_PPV_ARGS(&pdxi));
        if (SUCCEEDED(hr))
        {
            BOOL fIsFolder = FALSE;
            hr = _GetFolderness(apidl[0], &fIsFolder);
            if (SUCCEEDED(hr))
            {
                if (m_nLevel == 0)
                {
                    // Site picker: saved connections get a server icon so the
                    // "connection manager" semantics are visually distinct from
                    // remote directories (which show a folder icon).
                    SHSTOCKICONINFO sii = { sizeof(sii) };
                    if (SUCCEEDED(SHGetStockIconInfo(SIID_SERVER, SHGSI_ICONLOCATION, &sii)) && sii.szPath[0])
                        hr = pdxi->SetNormalIcon(sii.szPath, sii.iIcon);
                    else
                        hr = pdxi->SetNormalIcon(L"shell32.dll", 15);
                }
                else if (fIsFolder)
                {
                    // 目录：与本地一致的普通文件夹图标（shell32 索引 4）。
                    hr = pdxi->SetNormalIcon(L"shell32.dll", 4);
                }
                else
                {
                    // 文件：按扩展名取系统关联图标，让远程的 .pdf / .zip / .py 各自显示成
                    // 本地那样的图标，而不是清一色的"通用白纸"（shell32 索引 1）。
                    WCHAR fileName[260] = {};
                    PCFVITEMID item = IsOursItem(apidl[0]);
                    if (item) StringCchCopyN(fileName, ARRAYSIZE(fileName), item->szName, item->cchName);
                    PCWSTR ext = fileName[0] ? PathFindExtensionW(fileName) : L"";

                    ErfIconLocation icon = {};
                    WCHAR probe[64] = {};
                    BOOL done = FALSE;
                    if (ErfResolveIconByExtension(ext, icon))
                    {
                        hr = pdxi->SetNormalIcon(icon.path.c_str(), icon.index);
                        done = TRUE;
                    }
                    else if (ext[0] && SUCCEEDED(StringCchPrintfW(probe, ARRAYSIZE(probe), L"erf%s", ext)))
                    {
                        pex = new (std::nothrow) CErfExtractIcon(probe);   // 机制见类上方注释
                        done = (pex != NULL);
                    }
                    if (!done)
                        hr = pdxi->SetNormalIcon(L"shell32.dll", 1);        // 回退：通用文件图标

                    static LONG s_iconLogged = 0;   // 每项每次重绘都会走到，只留前 20 条
                    if (InterlockedIncrement(&s_iconLogged) <= 20)
                        ProbeLog(L"[ICON] ext=%s own=%d hr=0x%08X", ext, pex ? 1 : 0, hr);
                }
            }
            if (SUCCEEDED(hr) && !pex)
            {
                hr = pdxi->QueryInterface(riid, ppv);
            }
            pdxi->Release();
        }
        if (pex && SUCCEEDED(hr))
        {
            hr = pex->QueryInterface(riid, ppv);
            pex->Release();
        }
    }
    else if (riid == IID_IDataObject)
    {
        // Stage 1: keep the SHELL's data object (IDList etc.) and attach our
        // virtual-file content to it through pdtInner, instead of substituting
        // our own object — the substitution is what destabilised the shell.
        // Site-picker rows (level 0) are connection entries, never files.
        if (m_nLevel < 1)
        {
            hr = SHCreateDataObject(m_pidl, cidl, apidl, NULL, riid, ppv);
        }
        else
        {
            IDataObject *inner = NULL;
            hr = CRemoteDataObject::Create(IID_IDataObject, (void **)&inner);
            if (SUCCEEDED(hr) && inner)
            {
                CRemoteDataObject *obj = static_cast<CRemoteDataObject *>(inner);
                // Keep our object ATTACHED in every case -- the shell's own
                // SHCreateDataObject composite is what lands on the clipboard, and
                // dropping our inner object (tried 2026-09-06) removes
                // FileGroupDescriptorW/FileContents from it, so a later paste has
                // nothing to read and fails with E_NOTIMPL (0x80004001).
                // Instead an object born inside a menu/drag probe is marked so its
                // cold answers REFUSE the virtual-file formats instead of blocking
                // the UI thread or reporting a half-built tree.
                BOOL probing = UiFetchSuppressed();
                if (probing) obj->SuppressFetch();
                for (UINT i = 0; i < cidl; i++)
                {
                    WCHAR name[MAX_PATH] = {};
                    if (FAILED(_GetName(apidl[i], name, ARRAYSIZE(name)))) continue;
                    BOOL isFolder = FALSE;
                    _GetFolderness(apidl[i], &isFolder);
                    // Cache-only lookup: never start a network fetch from here
                    // (this runs on the shell's thread while it builds menus).
                    ULONGLONG size = 0;
                    DWORD mtime = 0;
                    FTPENTRY found;
                    if (FtpCacheFindOne(m_szSiteName, m_szRemotePath, name, &found))
                    {
                        size = found.dwSize;
                        mtime = found.dwMtime;
                    }
                    obj->Add(m_szSiteName, m_szRemotePath, name, size, mtime, isFolder);
                }
                // 票据模式：Ctrl+C 只产出一张 .erfdl（几百字节），真正下载等双击票据时才开始。
                if (ErfUseTransferTicket() && obj->ConvertToTicket(m_szSiteName))
                {
                    ProbeLog(L"[DATAOBJ] ticket mode: served .erfdl instead of payload");
                }
                else
                {
                    // 趁用户还在想"粘到哪儿"，后台先把选中文件夹的子树列进缓存，
                    // 免得真正粘贴时在 UI 线程上同步拉整棵树（见 CRemoteDataObject::Prewarm）。
                    obj->Prewarm();
                }
                hr = SHCreateDataObject(m_pidl, cidl, apidl, inner, riid, ppv);
                inner->Release();
                ProbeLog(L"[DATAOBJ] attached inner cidl=%u site='%s' path='%s' hr=0x%08X probe=%d",
                         cidl, m_szSiteName, m_szRemotePath, hr, (int)probing);
            }
        }
    }
    else if (riid == IID_IPropertyStore)
    {
        // Standard Properties dialog needs a per-item IPropertyStore before it
        // will open (and load our property sheet handlers). Provide the remote
        // metadata we already cache; write-back is handled by the property
        // sheet page / our commands.
        if (cidl >= 1)
        {
            WCHAR site[64] = {}, folder[512] = {}, name[MAX_PATH] = {};
            // The folder object already knows the full remote path. The PIDL
            // only contains the path components relative to StartPath.
            StringCchCopy(site, ARRAYSIZE(site), m_szSiteName);
            StringCchCopy(folder, ARRAYSIZE(folder), m_szRemotePath[0] ? m_szRemotePath : L"/");
            // Level 0 (site picker): the item is a saved connection — the
            // folder PIDL has no site segment; build the store from the site
            // name alone (GetValue branches on empty szSite).
            if (SUCCEEDED(_GetName(apidl[0], name, ARRAYSIZE(name))))
            {
                CFolderViewImplPropStore *ps = new (std::nothrow) CFolderViewImplPropStore(site, folder, name);
                hr = ps ? S_OK : E_OUTOFMEMORY;
                if (SUCCEEDED(hr))
                {
                    hr = ps->QueryInterface(riid, ppv);
                    ps->Release();
                }
            }
        }
    }
    else if (riid == IID_IQueryAssociations)
    {
        BOOL fIsFolder = FALSE;
        hr = _GetFolderness(apidl[0], &fIsFolder);
        if (SUCCEEDED(hr))
        {
            // LEVEL/ROLE-SEPARATED semantics (2026-09-03):
            //  * FOLDER items — saved sites (level 0 picker) AND remote
            //    directories (level >= 1) — are NAVIGABLE containers. They
            //    resolve to RemoteFsMicrosoftCoreType, which carries the
            //    context-menu/property-sheet handlers but NO shell\open verb,
            //    so double-click navigates (Explorer container semantics).
            //  * FILE items resolve to RemoteFsFileType, a file-only ProgID
            //    that additionally registers shell\open -> CLI open "%1".
            //    This keeps the open verb OFF the site/directory items (a
            //    shared ProgID made double-clicking a saved site launch the
            //    CLI instead of navigating — see 3c45346 regression).
            if (fIsFolder)
            {
                ASSOCIATIONELEMENT const rgAssocFolder[] =
                {
                    { ASSOCCLASS_PROGID_STR, NULL, L"RemoteFsMicrosoftCoreType"},
                    { ASSOCCLASS_FOLDER, NULL, NULL},
                };
                hr = AssocCreateForClasses(rgAssocFolder, ARRAYSIZE(rgAssocFolder), riid, ppv);
            }
            else
            {
                ASSOCIATIONELEMENT const rgAssocItem[] =
                {
                    { ASSOCCLASS_PROGID_STR, NULL, L"RemoteFsFileType"},
                };
                hr = AssocCreateForClasses(rgAssocItem, ARRAYSIZE(rgAssocItem), riid, ppv);
            }
        }
    }
    else
    {
        hr = E_NOINTERFACE;
    }
    return hr;
}
catch (...)
{
    // Stack overflow cannot be continued from, but the 466KB-frame
    // root cause is fixed; this guard converts any other escaping
    // fault into a clean failure instead of an Explorer crash.
    return E_FAIL;
}

//  Retrieves the display name for the specified file object or subfolder.
HRESULT CFolderViewImplFolder::GetDisplayNameOf(PCUITEMID_CHILD pidl, SHGDNF shgdnFlags, STRRET *pName)
try
{   // 2026-09-20 stop-the-bleed: no exception may ever escape back into the shell. /EHa lets catch(...) also catch SEH; the fault is logged by the VEH and the call fails cleanly.
    ProbeLog(L"[NAME] GetDisplayNameOf flags=0x%X", shgdnFlags);
    HRESULT hr = S_OK;
    if (shgdnFlags & (SHGDN_FORPARSING | SHGDN_FORADDRESSBAR))
    {
        WCHAR szDisplayName[MAX_PATH];
        if (shgdnFlags & SHGDN_INFOLDER)
        {
            // This form of the display name needs to be handled by ParseDisplayName.
            hr = _GetName(pidl, szDisplayName, ARRAYSIZE(szDisplayName));
        }
        else
        {
            // Server-style address: "<site>:/<unix path>[/<child>]"
            // (used for both the address bar and FORPARSING, keeping input/output symmetric).
            WCHAR site[64] = {}, path[600] = {};
            BOOL hasSite = GetPidlSite(m_pidl, site, ARRAYSIZE(site));
            // The folder object carries the full path including StartPath.
            StringCchCopy(path, ARRAYSIZE(path), m_szRemotePath[0] ? m_szRemotePath : L"/");
            BOOL siteFromPidl = FALSE;   // child PIDL IS the site root itself
            if (!hasSite)
            {
                // Site picker root: the child PIDL itself may BE the site segment
                // (e.g. address bar shows the site root -> want "WSL-FTP:/").
                WCHAR childSite[64];
                if (GetPidlSite((PCIDLIST_ABSOLUTE)pidl, childSite, ARRAYSIZE(childSite)))
                {
                    StringCchCopy(site, ARRAYSIZE(site), childSite);
                    hasSite = TRUE;
                    const FTPSITE *s = FtpSiteFind(site);
                    StringCchCopy(path, ARRAYSIZE(path), (s && s->startPath[0]) ? s->startPath : L"/");
                    siteFromPidl = TRUE;
                }
            }

            WCHAR szName[MAX_PATH] = {};
            hr = _GetName(pidl, szName, ARRAYSIZE(szName));
            if (SUCCEEDED(hr))
            {
                if (hasSite)
                {
                    StringCchPrintf(szDisplayName, ARRAYSIZE(szDisplayName), L"%s:%s", site, path);
                    if (!siteFromPidl && szName[0])
                    {
                        // Append the child name ("WSL-FTP:/file" at the site root,
                        // "WSL-FTP:/tmp/file" in deep folders).
                        BOOL pathIsRoot = (path[0] == L'/' && !path[1]);
                        if (!pathIsRoot) StringCchCat(szDisplayName, ARRAYSIZE(szDisplayName), L"/");
                        StringCchCat(szDisplayName, ARRAYSIZE(szDisplayName), szName);
                    }
                    // siteFromPidl: the site root itself -> keep just "WSL-FTP:/"
                    // Explorer commonly combines SHGDN_FORPARSING and
                    // SHGDN_FORADDRESSBAR in one request.  FORPARSING is an
                    // implementation detail needed by the shell, but the
                    // address bar must never expose that private CLSID form.
                    // Keep the public ERF address whenever this is an
                    // address-bar request; return the qualified parsing name
                    // only for a pure parsing-name request below.
                    if (shgdnFlags & SHGDN_FORADDRESSBAR)
                    {
                        WCHAR erfAddress[MAX_PATH];
                        HRESULT ehr = StringCchPrintf(erfAddress, ARRAYSIZE(erfAddress), L"erf:%s", szDisplayName);
                        if (SUCCEEDED(ehr)) return StringToStrRet(erfAddress, pName);
                        return ehr;
                    }
                    // A desktop-level parsing name must identify the namespace
                    // root that owns the site:/ grammar.  It is private Shell
                    // plumbing and is deliberately not returned to the address
                    // bar (handled above).
                    if (SUCCEEDED(hr) && (shgdnFlags & SHGDN_FORPARSING))
                    {
                        WCHAR qualified[MAX_PATH];
                        HRESULT qhr = StringCchPrintf(qualified, ARRAYSIZE(qualified),
                            L"::{C816CE0E-728C-4FC9-98E5-D0B35B384597}\\%s", szDisplayName);
                        if (SUCCEEDED(qhr)) return StringToStrRet(qualified, pName);
                        return qhr;
                    }
                }
                else
                {
                    // Site picker root has no site segment; fall back to the plain name.
                    StringCchCopy(szDisplayName, ARRAYSIZE(szDisplayName), szName);
                }
            }
        }
        if (SUCCEEDED(hr))
        {
            hr = StringToStrRet(szDisplayName, pName);
        }
    }
    else
    {
        PWSTR pszName;
        hr = _GetName(pidl, &pszName);
        if (SUCCEEDED(hr))
        {
            hr = StringToStrRet(pszName, pName);
            CoTaskMemFree(pszName);
        }
    }
    return hr;
}
catch (...)
{
    // Stack overflow cannot be continued from, but the 466KB-frame
    // root cause is fixed; this guard converts any other escaping
    // fault into a clean failure instead of an Explorer crash.
    return E_FAIL;
}

//  Sets the display name of a file object or subfolder, changing
//  the item identifier in the process.
HRESULT CFolderViewImplFolder::SetNameOf(HWND hwnd, PCUITEMID_CHILD pidl,
                                         PCWSTR pszName, DWORD /* uFlags */, PITEMID_CHILD *ppidlOut)
try
{   // 2026-09-20 stop-the-bleed: no exception may ever escape back into the shell. /EHa lets catch(...) also catch SEH; the fault is logged by the VEH and the call fails cleanly.
    if (ppidlOut) *ppidlOut = NULL;
    if (!pidl || !pszName || !pszName[0]) return E_INVALIDARG;
    WCHAR oldName[MAX_PATH], oldPath[600], newPath[600];
    HRESULT hr = _GetName(pidl, oldName, ARRAYSIZE(oldName));
    if (FAILED(hr)) return hr;
    PCWSTR base = m_szRemotePath[0] ? m_szRemotePath : L"/";
    if (base[0] == L'/' && !base[1])
    {
        StringCchPrintf(oldPath, ARRAYSIZE(oldPath), L"/%s", oldName);
        StringCchPrintf(newPath, ARRAYSIZE(newPath), L"/%s", pszName);
    }
    else
    {
        StringCchPrintf(oldPath, ARRAYSIZE(oldPath), L"%s/%s", base, oldName);
        StringCchPrintf(newPath, ARRAYSIZE(newPath), L"%s/%s", base, pszName);
    }
    if (RunFtpOperation(m_szSiteName, L"rename", oldPath, newPath) != 0)
    {
        ErfMessageBoxW(hwnd, ExplorerText(L"error.rename_failed", L"重命名失败。", L"Rename failed."), ExplorerText(L"dialog.remote", L"远程", L"Remote"), MB_OK | MB_ICONERROR);
        return E_FAIL;
    }
    BOOL folder = FALSE; int size = 0;
    _GetFolderness(pidl, &folder); _GetSize(pidl, &size);
    if (ppidlOut) hr = CreateChildID(pszName, m_nLevel + 1, size > 0 ? size : 1, 3, folder, ppidlOut);
    // Optimistic fast path: patch the rename into the cache (no network),
    // notify immediately so the view shows the new name at once, then quietly
    // prefetch the real listing to correct metadata in the background.
    FtpCachePatchRename(m_szSiteName, m_szRemotePath, oldName, pszName);
    FtpNotifyUpdateDir(m_pidl);
    FtpPrefetchQuiet(m_szSiteName, m_szRemotePath);
    return SUCCEEDED(hr) ? S_OK : hr;
}
catch (...)
{
    // Stack overflow cannot be continued from, but the 466KB-frame
    // root cause is fixed; this guard converts any other escaping
    // fault into a clean failure instead of an Explorer crash.
    return E_FAIL;
}

//  IPersist method
HRESULT CFolderViewImplFolder::GetClassID(CLSID *pClassID)
{
    *pClassID = CLSID_FolderViewImpl;
    return S_OK;
}

//  IPersistFolder method
HRESULT CFolderViewImplFolder::Initialize(PCIDLIST_ABSOLUTE pidl)
{
    m_pidl = ILCloneFull(pidl);
    return m_pidl ? S_OK : E_FAIL;
}

//  IShellFolder2 methods
HRESULT CFolderViewImplFolder::EnumSearches(IEnumExtraSearch **ppEnum)
{
    *ppEnum = NULL;
    return E_NOINTERFACE;
}

//  Retrieves the default sorting and display column (indices from GetDetailsOf).
HRESULT CFolderViewImplFolder::GetDefaultColumn(DWORD /* dwRes */,
                                                ULONG *pSort,
                                                ULONG *pDisplay)
{
    *pSort = 0;
    *pDisplay = 0;
    return S_OK;
}

//  Retrieves the default state for a specified column.
//  Friendly type name for the "Type" column, resolved by Explorer's own
//  association system (same strings the shell shows for local files).
//  Rule: a dotfile with no second dot (.bashrc) has NO extension; otherwise
//  the extension is from the LAST dot (.hidden-test.txt -> ".txt",
//  archive.tar.gz -> ".gz").
static BOOL GetFriendlyType(PCWSTR name, BOOL fIsFolder, PWSTR out, UINT cch)
{
    if (fIsFolder)
    {
        SHFILEINFOW sfi = {};
        if (SHGetFileInfoW(L"x", FILE_ATTRIBUTE_DIRECTORY, &sfi, sizeof(sfi),
                           SHGFI_TYPENAME | SHGFI_USEFILEATTRIBUTES) && sfi.szTypeName[0])
        {
            StringCchCopy(out, cch, sfi.szTypeName);
            return TRUE;
        }
        StringCchCopy(out, cch, ExplorerText(L"type.folder", L"文件夹", L"Folder"));
        return TRUE;
    }

    const WCHAR *dot = wcsrchr(name, L'.');
    // no dot / dot is the first char (dotfile w/o second dot) / trailing dot -> no extension
    if (!dot || dot == name || !dot[1])
    {
        SHFILEINFOW sfi = {};
        if (SHGetFileInfoW(L"x", FILE_ATTRIBUTE_NORMAL, &sfi, sizeof(sfi),
                           SHGFI_TYPENAME | SHGFI_USEFILEATTRIBUTES) && sfi.szTypeName[0])
        {
            StringCchCopy(out, cch, sfi.szTypeName);
            return TRUE;
        }
        StringCchCopy(out, cch, ExplorerText(L"type.file", L"文件", L"File"));
        return TRUE;
    }

    // Cache ext -> friendly type (GetDetailsOf is called per item per column).
    static struct { WCHAR ext[16]; WCHAR type[64]; } s_cache[32];
    static int s_n = 0;
    for (int i = 0; i < s_n; i++)
        if (!_wcsicmp(s_cache[i].ext, dot))
        {
            StringCchCopy(out, cch, s_cache[i].type);
            return TRUE;
        }

    WCHAR buf[128] = {};
    DWORD cchBuf = ARRAYSIZE(buf);
    HRESULT hr = AssocQueryStringW(ASSOCF_NONE, ASSOCSTR_FRIENDLYDOCNAME, dot, NULL, buf, &cchBuf);
    if (FAILED(hr) || !buf[0])
        StringCchPrintf(buf, ARRAYSIZE(buf), ExplorerText(L"type.extension_file", L"%s 文件", L"%s file"), dot + 1);   // unknown extension

    int slot = (s_n < 32) ? s_n++ : 0;
    StringCchCopyN(s_cache[slot].ext, ARRAYSIZE(s_cache[slot].ext), dot, ARRAYSIZE(s_cache[slot].ext) - 1);
    StringCchCopy(s_cache[slot].type, ARRAYSIZE(s_cache[slot].type), buf);
    StringCchCopy(out, cch, buf);
    return TRUE;
}

// ── 列顺序：语义属性号（站点设置 ColumnOrder）────────────────────────────────
// 翻译表与宽度表在 ColumnModel.h（纯逻辑，可脱离 shell 单独编译测试）。
// 非法值整体回退默认；列宽/表头/取值/排序/MapColumnToSCID 共用同一个入口。
static void ColumnOrderForSite(PCWSTR siteName, int out[ERF_COLUMN_COUNT])
{
    const FTPSITE *s = (siteName && siteName[0]) ? FtpSiteFind(siteName) : NULL;
    ErfParseColumnOrder(s ? s->columnOrder : "", out);
}

// 站点设置的原始串（空 = 默认），只用于日志。
static const char *FtpSiteColumnOrderSpec(PCWSTR siteName)
{
    const FTPSITE *s = (siteName && siteName[0]) ? FtpSiteFind(siteName) : NULL;
    return (s && s->columnOrder[0]) ? s->columnOrder : ErfDefaultColumnOrder;
}

int CFolderViewImplFolder::SemanticColumn(UINT iColumn) const
{
    // 站点选择器（level 0）是连接管理器，列固定、不可自定义。
    if (m_nLevel == 0) return (iColumn < 6) ? (int)iColumn : -1;
    if (iColumn >= ERF_COLUMN_COUNT) return -1;
    int order[ERF_COLUMN_COUNT];
    ColumnOrderForSite(m_szSiteName, order);
    return order[iColumn];
}

HRESULT CFolderViewImplFolder::GetDefaultColumnState(UINT iColumn, SHCOLSTATEF *pcsFlags)
{
    if (m_nLevel == 0)
    {
        if (iColumn >= 6) return E_INVALIDARG;
        *pcsFlags = SHCOLSTATE_ONBYDEFAULT;
        if (iColumn == 3)      *pcsFlags |= SHCOLSTATE_TYPE_INT;   // Port
        else                   *pcsFlags |= SHCOLSTATE_TYPE_STR;
        return S_OK;
    }
    int sem = SemanticColumn(iColumn);
    if (sem < 0) return E_INVALIDARG;
    *pcsFlags = SHCOLSTATE_ONBYDEFAULT;
    switch (sem)
    {
    case 0:  *pcsFlags |= SHCOLSTATE_TYPE_STR;  break;   // 名称
    case 1:  *pcsFlags |= SHCOLSTATE_TYPE_STR;  break;   // 类型
    case 2:  *pcsFlags |= SHCOLSTATE_TYPE_INT;  break;   // 大小
    case 3:  *pcsFlags |= SHCOLSTATE_TYPE_DATE; break;   // 修改时间
    case 4:  *pcsFlags |= SHCOLSTATE_TYPE_STR;  break;   // 权限
    case 5:  *pcsFlags |= SHCOLSTATE_TYPE_STR;  break;   // 所有者
    case 6:  *pcsFlags |= SHCOLSTATE_TYPE_INT;  break;   // 所有者 ID
    case 7:  *pcsFlags |= SHCOLSTATE_TYPE_STR;  break;   // 组
    default: *pcsFlags |= SHCOLSTATE_TYPE_INT;  break;   // 组 ID
    }
    return S_OK;
}

//  Column value for a saved site (level-0 site picker). Semantics: a
//  connection manager, NOT a remote directory — columns describe the
//  connection, not file metadata.
static BOOL GetSiteColumnValue(PCWSTR siteName, UINT col, PWSTR out, UINT cch)
{
    const FTPSITE *s = FtpSiteFind(siteName);
    if (!s) return FALSE;
    switch (col)
    {
    case 0: StringCchCopy(out, cch, s->name); break;
    case 1: StringCchCopy(out, cch, s->host); break;
    case 2: StringCchCopy(out, cch, s->type); break;
    case 3: StringCchPrintf(out, cch, L"%d", s->port); break;
    case 4: StringCchCopy(out, cch, s->user); break;
    case 5: StringCchCopy(out, cch, s->startPath); break;
    default: return FALSE;
    }
    return TRUE;
}

//  Requests the GUID of the default search object for the folder.
HRESULT CFolderViewImplFolder::GetDefaultSearchGUID(GUID * /* pguid */)
{
    return E_NOTIMPL;
}

//  Helper function for getting the display name for a column.
//  IMPORTANT: If cch is set to 0 the value is returned in the VARIANT.
HRESULT CFolderViewImplFolder::_GetColumnDisplayName(PCUITEMID_CHILD pidl,
                                                     const PROPERTYKEY *pkey,
                                                     VARIANT *pv,
                                                     PWSTR pszRet,
                                                     UINT cch)
{
    if (m_nLevel == 0)
    {
        // Site-picker rows (level 0) carry CONNECTION metadata only; they have
        // no remote site context (m_szSiteName is empty). Resolving remote-file
        // properties here would LIST '/' with an empty site, fail, and blank
        // the cells — seen when navigating BACK to the site picker.
        if (pv) { pv->vt = VT_EMPTY; return S_OK; }
        if (pszRet && cch) { pszRet[0] = 0; return S_OK; }
        return E_NOTIMPL;
    }
    BOOL fIsFolder = FALSE;
    HRESULT hr = _GetFolderness(pidl, &fIsFolder);
    if (FAILED(hr)) return hr;
    WCHAR name[MAX_PATH];
    hr = _GetName(pidl, name, ARRAYSIZE(name));
    if (FAILED(hr)) return hr;
    ITEMDATA meta = {};
    GetItemMeta(m_szSiteName, m_szRemotePath, name, &meta, m_pidl);

    WCHAR szVal[256] = {};
    if (IsEqualPropertyKey(*pkey, PKEY_ItemNameDisplay))
    {
        StringCchCopy(szVal, ARRAYSIZE(szVal), name);
    }
    else if (IsEqualPropertyKey(*pkey, PKEY_Remote_Type))
    {
        GetFriendlyType(name, fIsFolder, szVal, ARRAYSIZE(szVal));
    }
    else if (IsEqualPropertyKey(*pkey, PKEY_Remote_Permissions))
    {
        FormatMode(meta.dwMode, meta.fIsFolder, meta.fIsSymlink, szVal, ARRAYSIZE(szVal));
    }
    else if (IsEqualPropertyKey(*pkey, PKEY_Remote_Owner))
    {
        StringCchCopy(szVal, ARRAYSIZE(szVal), meta.szOwner);
    }
    else if (IsEqualPropertyKey(*pkey, PKEY_Remote_OwnerUid))
    {
        if (meta.dwUid != 0xFFFFFFFF) StringCchPrintf(szVal, ARRAYSIZE(szVal), L"%u", meta.dwUid);
    }
    else if (IsEqualPropertyKey(*pkey, PKEY_Remote_Group))
    {
        StringCchCopy(szVal, ARRAYSIZE(szVal), meta.szGroup);
    }
    else if (IsEqualPropertyKey(*pkey, PKEY_Remote_GroupGid))
    {
        if (meta.dwGid != 0xFFFFFFFF) StringCchPrintf(szVal, ARRAYSIZE(szVal), L"%u", meta.dwGid);
    }
    else if (IsEqualPropertyKey(*pkey, PKEY_Remote_Size))
    {
        FormatSize(meta.dwSize, meta.fIsFolder, szVal, ARRAYSIZE(szVal));
    }
    else if (IsEqualPropertyKey(*pkey, PKEY_Remote_Modified))
    {
        FormatMtime(meta.dwMtime, meta.serverOffsetMinutes, szVal, ARRAYSIZE(szVal));
    }
    else
    {
        return E_NOTIMPL;
    }

    if (pv != NULL)
    {
        pv->vt = VT_BSTR;
        pv->bstrVal = SysAllocString(szVal);
        hr = pv->bstrVal ? S_OK : E_OUTOFMEMORY;
    }
    else
    {
        hr = StringCchCopy(pszRet, cch, szVal);
    }
    return hr;
}

//  Retrieves detailed information, identified by a
//  property set ID (FMTID) and property ID (PID),
//  on an item in a Shell folder.
HRESULT CFolderViewImplFolder::GetDetailsEx(PCUITEMID_CHILD pidl,
                                            const PROPERTYKEY *pkey,
                                            VARIANT *pv)
{
    BOOL pfIsFolder = FALSE;
    HRESULT hr = _GetFolderness(pidl, &pfIsFolder);
    if (SUCCEEDED(hr))
    {
        if (!pfIsFolder && IsEqualPropertyKey(*pkey, PKEY_PropList_PreviewDetails))
        {
            // This proplist indicates what properties are shown in the details pane at the bottom of the explorer browser.
            pv->vt = VT_BSTR;
            pv->bstrVal = SysAllocString(L"prop:Remote.Permissions;Remote.Owner;Remote.Group;Remote.Size;Remote.Modified");
            hr = pv->bstrVal ? S_OK : E_OUTOFMEMORY;
        }
        else
        {
            hr = _GetColumnDisplayName(pidl, pkey, pv, NULL, 0);
        }
    }
    return hr;
}

//  Retrieves detailed information, identified by a
//  column index, on an item in a Shell folder.
HRESULT CFolderViewImplFolder::GetDetailsOf(PCUITEMID_CHILD pidl,
                                            UINT iColumn,
                                            SHELLDETAILS *pDetails)
{
    PROPERTYKEY key;
    HRESULT hr = MapColumnToSCID(iColumn, &key);
    // 列宽按**语义属性号**给（宽度表见 ColumnModel.h）：站点改了列顺序，
    // 宽度跟着那一列走，不会出现"某一列宽得离谱、另一列正常"的错位。
    pDetails->cxChar = ErfColumnWidthChars(SemanticColumn(iColumn), m_nLevel == 0);
    WCHAR szRet[MAX_PATH];

    if (!pidl)
    {
        // 每个视图取一次列头，把生效的列顺序写进探针日志：
        // 列宽/表头/排序一旦错位，先看这一行就能判断是不是列顺序没生效。
        if (m_nLevel >= 1 && iColumn == 0)
        {
            int order[ERF_COLUMN_COUNT];
            ColumnOrderForSite(m_szSiteName, order);
            ProbeLog(L"[COLORDER] site='%s' spec='%S' -> %d %d %d %d %d %d %d %d %d",
                     m_szSiteName, FtpSiteColumnOrderSpec(m_szSiteName),
                     order[0], order[1], order[2], order[3], order[4],
                     order[5], order[6], order[7], order[8]);
        }
        // No item means we're returning information about the column itself.
        // The FTP root (level 0) is a CONNECTION PICKER, not a remote
        // directory — it gets its own column set describing the connection.
        if (m_nLevel == 0)
        {
            switch (iColumn)
            {
            case 0:
                pDetails->fmt = LVCFMT_LEFT;
                hr = StringCchCopy(szRet, ARRAYSIZE(szRet), ExplorerText(L"column.name",L"名称",L"Name"));
                break;
            case 1:
                pDetails->fmt = LVCFMT_LEFT;
                hr = StringCchCopy(szRet, ARRAYSIZE(szRet), ExplorerText(L"column.host",L"主机",L"Host"));
                break;
            case 2:
                pDetails->fmt = LVCFMT_LEFT;
                hr = StringCchCopy(szRet, ARRAYSIZE(szRet), ExplorerText(L"column.protocol",L"协议",L"Protocol"));
                break;
            case 3:
                pDetails->fmt = LVCFMT_RIGHT;
                hr = StringCchCopy(szRet, ARRAYSIZE(szRet), ExplorerText(L"column.port",L"端口",L"Port"));
                break;
            case 4:
                pDetails->fmt = LVCFMT_LEFT;
                hr = StringCchCopy(szRet, ARRAYSIZE(szRet), ExplorerText(L"column.user",L"用户",L"User"));
                break;
            case 5:
                pDetails->fmt = LVCFMT_LEFT;
                hr = StringCchCopy(szRet, ARRAYSIZE(szRet), ExplorerText(L"column.start_path",L"起始路径",L"Start Path"));
                break;
            default:
                hr = E_FAIL;
                break;
            }
        }
        else
        {
            // 表头按**语义属性号**取，站点自定义列顺序后表头跟着列走。
            switch (SemanticColumn(iColumn))
            {
            case 0:
                pDetails->fmt = LVCFMT_LEFT;
                hr = StringCchCopy(szRet, ARRAYSIZE(szRet), ExplorerText(L"column.name",L"名称",L"Name"));
                break;
            case 1:
                pDetails->fmt = LVCFMT_LEFT;
                hr = StringCchCopy(szRet, ARRAYSIZE(szRet), ExplorerText(L"column.type",L"类型",L"Type"));
                break;
            case 2:
                pDetails->fmt = LVCFMT_RIGHT;
                hr = StringCchCopy(szRet, ARRAYSIZE(szRet), ExplorerText(L"column.size",L"大小",L"Size"));
                break;
            case 3:
                pDetails->fmt = LVCFMT_LEFT;
                hr = StringCchCopy(szRet, ARRAYSIZE(szRet), ExplorerText(L"column.modified",L"修改日期",L"Modified"));
                break;
            case 4:
                pDetails->fmt = LVCFMT_LEFT;
                hr = StringCchCopy(szRet, ARRAYSIZE(szRet), ExplorerText(L"column.permissions",L"权限",L"Permissions"));
                break;
            case 5:
                pDetails->fmt = LVCFMT_LEFT;
                hr = StringCchCopy(szRet, ARRAYSIZE(szRet), ExplorerText(L"column.owner",L"所有者",L"Owner"));
                break;
            case 6:
                pDetails->fmt = LVCFMT_RIGHT;
                hr = StringCchCopy(szRet, ARRAYSIZE(szRet), ExplorerText(L"column.uid",L"UID",L"UID"));
                break;
            case 7:
                pDetails->fmt = LVCFMT_LEFT;
                hr = StringCchCopy(szRet, ARRAYSIZE(szRet), ExplorerText(L"column.group",L"组",L"Group"));
                break;
            case 8:
                pDetails->fmt = LVCFMT_RIGHT;
                hr = StringCchCopy(szRet, ARRAYSIZE(szRet), ExplorerText(L"column.gid",L"GID",L"GID"));
                break;
            default:
                // GetDetailsOf is called with increasing column indices until failure.
                hr = E_FAIL;
                break;
            }
        }
    }
    else if (SUCCEEDED(hr))
    {
        if (m_nLevel == 0)
        {
            WCHAR siteName[MAX_PATH] = {};
            hr = _GetName(pidl, siteName, ARRAYSIZE(siteName));
            if (SUCCEEDED(hr) && GetSiteColumnValue(siteName, iColumn, szRet, ARRAYSIZE(szRet)))
                hr = S_OK;
            else
                hr = E_FAIL;
        }
        else
        {
            hr = _GetColumnDisplayName(pidl, &key, NULL, szRet, ARRAYSIZE(szRet));
        }
    }

    if (SUCCEEDED(hr))
    {
        hr = StringToStrRet(szRet, &pDetails->str);
    }

    return hr;
}

//  Converts a column name to the appropriate
//  property set ID (FMTID) and property ID (PID).
HRESULT CFolderViewImplFolder::MapColumnToSCID(UINT iColumn, PROPERTYKEY *pkey)
{
    HRESULT hr = S_OK;
    if (m_nLevel == 0)
    {
        switch (iColumn)
        {
        case 0:  *pkey = PKEY_ItemNameDisplay; break;
        case 1:  *pkey = PKEY_Remote_SiteHost; break;
        case 2:  *pkey = PKEY_Remote_SiteProto; break;
        case 3:  *pkey = PKEY_Remote_SitePort; break;
        case 4:  *pkey = PKEY_Remote_SiteUser; break;
        case 5:  *pkey = PKEY_Remote_SiteStart; break;
        default: hr = E_FAIL; break;
        }
    }
    else
    {
        // 语义属性号 -> PROPERTYKEY。Explorer 用它做分组/排序/视图状态的标识，
        // 所以"列顺序"只影响显示位置，不影响某一列的身份。
        switch (SemanticColumn(iColumn))
        {
        case 0:  *pkey = PKEY_ItemNameDisplay;  break;
        case 1:  *pkey = PKEY_Remote_Type;      break;
        case 2:  *pkey = PKEY_Remote_Size;      break;
        case 3:  *pkey = PKEY_Remote_Modified;  break;
        case 4:  *pkey = PKEY_Remote_Permissions; break;
        case 5:  *pkey = PKEY_Remote_Owner;     break;
        case 6:  *pkey = PKEY_Remote_OwnerUid;  break;
        case 7:  *pkey = PKEY_Remote_Group;     break;
        case 8:  *pkey = PKEY_Remote_GroupGid;  break;
        default: hr = E_FAIL; break;
        }
    }
    return hr;
}

//IPersistFolder2 methods
//  Retrieves the PIDLIST_ABSOLUTE for the folder object.
HRESULT CFolderViewImplFolder::GetCurFolder(PIDLIST_ABSOLUTE *ppidl)
{
    *ppidl = NULL;
    HRESULT hr = m_pidl ? S_OK : E_FAIL;
    if (SUCCEEDED(hr))
    {
        *ppidl = ILCloneFull(m_pidl);
        hr = *ppidl ? S_OK : E_OUTOFMEMORY;
    }
    return hr;
}

// Ribbon opt-in: MSDN "Extending the Ribbon" — namespace extensions must
// request EP_Ribbon via IExplorerPaneVisibility::GetPaneState
// (EPS_FORCE | EPS_DEFAULT_ON) or Explorer falls back to the old command bar.
HRESULT CFolderViewImplFolder::GetPaneState(REFEXPLORERPANE ep, EXPLORERPANESTATE *pps)
{
    if (!pps) return E_POINTER;
    *pps = EPS_DEFAULT_OFF;
    if (IsEqualGUID(ep, EP_Ribbon))
    {
        *pps = EPS_FORCE | EPS_DEFAULT_ON;
        return S_OK;
    }
    return E_NOTIMPL;
}

// Item idlists passed to folder methods are guaranteed to have accessible memory as specified
// by the cbSize in the itemid.  However they may be loaded from a persisted form (for example
// shortcuts on disk) where they could be corrupted.  It is the shell folder's responsibility
// to make sure it's safe against corrupted or malicious itemids.
PCFVITEMID CFolderViewImplFolder::_IsValid(PCUIDLIST_RELATIVE pidl)
{
    PCFVITEMID pidmine = NULL;
    if (pidl)
    {
        pidmine = (PCFVITEMID)pidl;
        if (!(pidmine->cb && MYOBJID == pidmine->MyObjID))
        {
            pidmine = NULL;
        }
    }
    return pidmine;
}

HRESULT CFolderViewImplFolder::_GetName(PCUIDLIST_RELATIVE pidl, PWSTR pszName, int cchMax)
{
    PCFVITEMID pMyObj = _IsValid(pidl);
    HRESULT hr = pMyObj ? S_OK : E_INVALIDARG;
    if (SUCCEEDED(hr))
    {
        // StringCchCopy requires aligned strings, and itemids are not necessarily aligned.
        int i = 0;
        for ( ; i < cchMax; i++)
        {
            pszName[i] = pMyObj->szName[i];
            if (0 == pszName[i])
            {
                break;
            }
        }

        // Make sure the string is null-terminated.
        if (i == cchMax)
        {
            pszName[cchMax - 1] = 0;
        }
    }
    return hr;
}

HRESULT CFolderViewImplFolder::_GetName(PCUIDLIST_RELATIVE pidl, PWSTR *ppsz)
{
    *ppsz = 0;
    PCFVITEMID pMyObj = _IsValid(pidl);
    HRESULT hr = pMyObj ? S_OK : E_INVALIDARG;
    if (SUCCEEDED(hr))
    {
        int const cch = pMyObj->cchName;
        *ppsz = (PWSTR)CoTaskMemAlloc(cch * sizeof(**ppsz));
        hr = *ppsz ? S_OK : E_OUTOFMEMORY;
        if (SUCCEEDED(hr))
        {
            hr = _GetName(pidl, *ppsz, cch);
        }
    }
    return hr;
}


HRESULT CFolderViewImplFolder::_GetSides(PCUIDLIST_RELATIVE pidl, int *pSides)
{
    PCFVITEMID pMyObj = _IsValid(pidl);
    HRESULT hr = pMyObj ? S_OK : E_INVALIDARG;
    if (SUCCEEDED(hr))
    {
        *pSides = pMyObj->nSides;
    }
    return hr;
}

HRESULT CFolderViewImplFolder::_GetLevel(PCUIDLIST_RELATIVE pidl, int *pLevel)
{
    PCFVITEMID pMyObj = _IsValid(pidl);
    HRESULT hr = pMyObj ? S_OK : E_INVALIDARG;
    if (SUCCEEDED(hr))
    {
        *pLevel = pMyObj->nLevel;
    }
    else  // If this fails we are at level zero.
    {
        *pLevel = 0;
    }
    return hr;
}

HRESULT CFolderViewImplFolder::_GetSize(PCUIDLIST_RELATIVE pidl, int *pSize)
{
    PCFVITEMID pMyObj = _IsValid(pidl);
    HRESULT hr = pMyObj ? S_OK : E_INVALIDARG;
    if (SUCCEEDED(hr))
    {
        *pSize = pMyObj->nSize;
    }
    return hr;
}

HRESULT CFolderViewImplFolder::_GetFolderness(PCUIDLIST_RELATIVE pidl, BOOL *pfIsFolder)
{
    PCFVITEMID pMyObj = _IsValid(pidl);
    HRESULT hr = pMyObj ? S_OK : E_INVALIDARG;
    if (SUCCEEDED(hr))
    {
        *pfIsFolder = pMyObj->fIsFolder;
    }
    return hr;
}

HRESULT CFolderViewImplFolder::_ValidatePidl(PCUIDLIST_RELATIVE pidl)
{
    PCFVITEMID pMyObj = _IsValid(pidl);
    return pMyObj ? S_OK : E_INVALIDARG;
}

HRESULT CFolderViewImplFolder::CreateChildID(PCWSTR pszName, int nLevel, int nSize, int nSides, BOOL fIsFolder, PITEMID_CHILD *ppidl)
{
    // Sizeof an object plus the next cb plus the characters in the string.
    UINT nIDSize = sizeof(FVITEMID) +
                   sizeof(USHORT) +
                   (lstrlen(pszName) * sizeof(WCHAR)) +
                   sizeof(WCHAR);

    // Allocate and zero the memory.
    FVITEMID *lpMyObj = (FVITEMID *)CoTaskMemAlloc(nIDSize);

    HRESULT hr = lpMyObj ? S_OK : E_OUTOFMEMORY;
    if (SUCCEEDED(hr))
    {
        ZeroMemory(lpMyObj, nIDSize);
        lpMyObj->cb = static_cast<short>(nIDSize - sizeof(lpMyObj->cb));
        lpMyObj->MyObjID    = MYOBJID;
        lpMyObj->cchName    = (BYTE)(lstrlen(pszName) + 1);
        lpMyObj->nLevel     = (BYTE)nLevel;
        lpMyObj->nSize      = (BYTE)nSize;
        lpMyObj->nSides     = (BYTE)nSides;
        lpMyObj->fIsFolder  = (BOOL)fIsFolder;

        hr = StringCchCopy(lpMyObj->szName, lpMyObj->cchName, pszName);
        if (SUCCEEDED(hr))
        {
            *ppidl = (PITEMID_CHILD)lpMyObj;
        }
    }
    return hr;
}




CFolderViewImplEnumIDList::CFolderViewImplEnumIDList(DWORD grfFlags, int nLevel, PCWSTR pszSite, PCWSTR pszPath, CFolderViewImplFolder *pFolderViewImplShellFolder) :
    m_cRef(1), m_grfFlags(grfFlags), m_nLevel(nLevel), m_nItem(0), m_fSeeded(FALSE), m_pFolder(pFolderViewImplShellFolder)
{
    m_pFolder->AddRef();
    DllAddRef();   // 2026-09-20: pin the DLL while Explorer may hold this enumerator
    StringCchCopy(m_szSite, ARRAYSIZE(m_szSite), pszSite ? pszSite : L"");
    StringCchCopy(m_szPath, ARRAYSIZE(m_szPath), pszPath ? pszPath : L"/");
}

void CFolderViewImplEnumIDList::SeedData(std::vector<ITEMDATA> &&data)
{
    m_aData = std::move(data);
    m_fSeeded = TRUE;
}

CFolderViewImplEnumIDList::~CFolderViewImplEnumIDList()
{
    m_pFolder->Release();
    DllRelease();
}

HRESULT CFolderViewImplEnumIDList::QueryInterface(REFIID riid, void **ppv)
{
    static const QITAB qit[] = {
        QITABENT (CFolderViewImplEnumIDList, IEnumIDList),
        { 0 },
    };
    return QISearch(this, qit, riid, ppv);
}

ULONG CFolderViewImplEnumIDList::AddRef()
{
    return InterlockedIncrement(&m_cRef);
}

ULONG CFolderViewImplEnumIDList::Release()
{
    long cRef = InterlockedDecrement(&m_cRef);
    if (0 == cRef)
    {
        delete this;
    }
    return cRef;
}

// This initializes the enumerator.  In this case we set up a default array of items, this represents our
// data source.  In a real-world implementation the array would be replaced and would be backed by some
// other data source that you traverse and convert into IShellFolder item IDs.
// Explorer convention: folders first, then files; natural (numeric-aware) name order.
static int __cdecl CmpItems(void const *a, void const *b)
{
    ITEMDATA const *ia = (ITEMDATA const *)a;
    ITEMDATA const *ib = (ITEMDATA const *)b;
    if (!ia->szName[0] && !ib->szName[0]) return 0;
    if (!ia->szName[0]) return 1;    // terminator sorts last
    if (!ib->szName[0]) return -1;
    if (ia->fIsFolder != ib->fIsFolder) return ia->fIsFolder ? -1 : 1;
    return StrCmpLogicalW(ia->szName, ib->szName);
}
static void SortItems(ITEMDATA *a, int maxItems)
{
    int n = 0;
    while (n < maxItems && a[n].szName[0]) n++;
    if (n > 1) qsort(a, n, sizeof(ITEMDATA), CmpItems);
}

HRESULT CFolderViewImplEnumIDList::Initialize()
{
    if (m_fSeeded)
    {
        // Data was already materialized from the cache by EnumObjects (async
        // path). Never re-fetch; SortItems here matches the unseeded path.
        SortItems(m_aData.data(), (int)m_aData.size());
        return S_OK;
    }
    m_aData.clear();
    if (m_nLevel == 1)
    {
        // Enumerating children of level 0 (the site picker): list configured sites.
        // NOTE (2026-09-20 stack-overflow fix): this buffer MUST live on the heap.
        // A 256-entry FTPSITE array is ~466KB; as a stack local it made EVERY
        // Initialize() call reserve half a megabyte of stack (the frame covers all
        // branches in /Od builds) and overflowed Explorer threads on deep call
        // chains: delete via IFileOperation -> EnumObjects -> Initialize ->
        // __chkstk -> 0xC00000FD (dump 2026-09-19, fault rva 0x4D737).
        std::vector<FTPSITE> sites(MAX_OBJS);
        int n = FtpSitesGet(sites.data(), (int)sites.size());
        m_aData.reserve(n);
        for (int i = 0; i < n; i++)
        {
            ITEMDATA item = {};
            item.nLevel = 1;
            item.fIsFolder = TRUE;
            item.fIsSymlink = FALSE;
            StringCchCopy(item.szName, ARRAYSIZE(item.szName), sites[i].name);
            m_aData.push_back(item);
        }
    }
    else
    {
        std::vector<FTPENTRY> entries;
        // 只有"未播种"的枚举器会走到这里。当前 EnumObjects 对远程目录一律播种
        //（命中快照用快照、冷目录用占位条目 + 后台预取），所以正常路径不会到这里；
        // 真到了这里就是在调用线程上同步拉一次远程列表，必须留证据（2026-09-20）。
        ProbeLog(L"[ENUM] Initialize unseeded network LIST level=%d site='%s' path='%s'", m_nLevel, m_szSite, m_szPath);
        if (!FtpListCachedAll(m_szSite, m_szPath, entries)) return E_FAIL;
        m_aData.reserve(entries.size());
        for (auto const &entry : entries)
        {
            ITEMDATA item = {};
            item.nLevel = m_nLevel;
            item.dwMode = entry.dwMode;
            item.dwMtime = entry.dwMtime;
            item.serverOffsetMinutes = entry.serverOffsetMinutes;
            item.dwSize = entry.dwSize;
            item.dwUid = entry.dwUid;
            item.dwGid = entry.dwGid;
            item.fIsFolder = entry.fIsFolder;
            item.fIsSymlink = entry.fIsSymlink;
            StringCchCopy(item.szOwner, ARRAYSIZE(item.szOwner), entry.szOwner);
            StringCchCopy(item.szGroup, ARRAYSIZE(item.szGroup), entry.szGroup);
            StringCchCopy(item.szName, ARRAYSIZE(item.szName), entry.szName);
            m_aData.push_back(item);
        }
    }
    SortItems(m_aData.data(), (int)m_aData.size());
    return S_OK;
}

// Retrieves the specified number of item identifiers in
// the enumeration sequence and advances the current position
// by the number of items retrieved.
HRESULT CFolderViewImplEnumIDList::Next(ULONG celt, PITEMID_CHILD *rgelt, ULONG *pceltFetched)
{
    // NOTE (2026-??): the per-call "[ENUM] Next celt=" probe was also removed.
    // Explorer enumerates with celt=1 (one item per Next), so a 100k dir fired
    // 100k synchronous disk flushes here too — same log-storm cost as the
    // per-item probe that was removed above. Next() is now fully silent on the
    // hot path; the EnumObjects-level "[ENUM] prepared in X ms" line records
    // one log write per folder enumeration.
    ULONG celtFetched = 0;

    HRESULT hr = (pceltFetched || celt <= 1) ? S_OK : E_INVALIDARG;
    if (SUCCEEDED(hr))
    {
        ULONG i = 0;
        while (SUCCEEDED(hr) && i < celt && m_nItem < (int)m_aData.size())
        {
            // NOTE (2026-??): per-item "[ENUM] item=" probe deliberately removed.
            // Explorer's delete pre-count calls EnumObjects+Next over the whole
            // directory to count items, so a 100k-file folder fired 100k
            // synchronous fflush disk writes (ProbeLog) on the UI thread —
            // that log storm, not the enumeration itself, made the native
            // "scanning N items" window take seconds and scale linearly worse
            // with N. Enumeration is now silent in Next(); the EnumObjects-level
            // "[ENUM] prepared in X ms" probe still records one line per folder.
            BOOL fSkip = FALSE;
            // Dotfiles remain in the enumeration. Explorer filters them after
            // GetAttributesOf reports SFGAO_HIDDEN for the individual item.
            if (!fSkip)
            {
                if (m_aData[m_nItem].fIsFolder)
                {
                    if (!(m_grfFlags & SHCONTF_FOLDERS))
                    {
                        // this is a folder, but caller doesnt want folders
                        fSkip = TRUE;
                    }
                }
                else
                {
                    if (!(m_grfFlags & SHCONTF_NONFOLDERS))
                    {
                        // this is a file, but caller doesnt want files
                        fSkip = TRUE;
                    }
                }
            }

            if (!fSkip)
            {
                hr = m_pFolder->CreateChildID(m_aData[m_nItem].szName, m_nLevel, 1, 3, m_aData[m_nItem].fIsFolder, &rgelt[i]);
                if (SUCCEEDED(hr))
                {
                    celtFetched++;
                    i++;
                }
            }

            m_nItem++;
        }
    }

    if (pceltFetched)
    {
        *pceltFetched = celtFetched;
    }

    return (celtFetched == celt) ? S_OK : S_FALSE;
}

HRESULT CFolderViewImplEnumIDList::Skip(DWORD celt)
{
    m_nItem += celt;
    return S_OK;
}

HRESULT CFolderViewImplEnumIDList::Reset()
{
    m_nItem = 0;
    return S_OK;
}

HRESULT CFolderViewImplEnumIDList::Clone(IEnumIDList **ppenum)
{
    // this method is rarely used and it's acceptable to not implement it.
    *ppenum = NULL;
    return E_NOTIMPL;
}


// Reads the user-configured default view mode for Explorer folder views.
// Defaults to Details (see the GUI app settings, "Default view").
static FOLDERLOGICALVIEWMODE ReadDefaultViewMode()
{
    WCHAR buf[32] = {};
    DWORD cb = sizeof(buf);
    if (RegGetValueW(HKEY_CURRENT_USER, L"Software\\ExplorerRemoteFs", L"DefaultViewMode",
                     RRF_RT_REG_SZ, NULL, buf, &cb) == ERROR_SUCCESS && buf[0])
    {
        if (0 == StrCmpIW(buf, L"icons"))   return FLVM_ICONS;
        if (0 == StrCmpIW(buf, L"list"))    return FLVM_LIST;
        if (0 == StrCmpIW(buf, L"tiles"))   return FLVM_TILES;
        if (0 == StrCmpIW(buf, L"content")) return FLVM_CONTENT;
        if (0 == StrCmpIW(buf, L"details")) return FLVM_DETAILS;
    }
    return FLVM_DETAILS;   // default: 详细信息
}

class CFolderViewCB : public IShellFolderViewCB,
                      public IFolderViewSettings
{
public:
    CFolderViewCB() : _cRef(1) { DllAddRef(); }

    // IUnknown
    IFACEMETHODIMP QueryInterface(REFIID riid, void **ppv)
    {
        static const QITAB qit[] =
        {
            QITABENT(CFolderViewCB, IShellFolderViewCB),
            QITABENT(CFolderViewCB, IFolderViewSettings),
            { 0 },
        };
        return QISearch(this, qit, riid, ppv);
    }

    IFACEMETHODIMP_(ULONG) AddRef() { return InterlockedIncrement(&_cRef); }
    IFACEMETHODIMP_(ULONG) Release()
    {
        long cRef = InterlockedDecrement(&_cRef);
        if (0 == cRef)
        {
            DllRelease();
            delete this;
        }
        return cRef;
    }

    // IShellFolderViewCB
    IFACEMETHODIMP MessageSFVCB(UINT uMsg, WPARAM /* wParam */, LPARAM /* lParam */)
    {
        // SFVM_GETVIEWSTATE (0x23) asks the callback for FOLDERVIEWOPTIONS bits.
        // The value is stable legacy API; newer SDKs trimmed the enum, so the
        // constant is hardcoded here.
        if (uMsg == 0x23)
        {
            // FVO_SHOWEXT (0x80): force file extensions to be shown (Linux
            // semantics — no "hide known extensions" concept). The Ribbon's
            // "file extensions" checkbox renders checked & disabled here.
            return (HRESULT)0x80;
        }
        return E_NOTIMPL;
    }

    // IFolderViewSettings
    IFACEMETHODIMP GetColumnPropertyList(REFIID /* riid */, void **ppv)
        { *ppv = NULL; return E_NOTIMPL; }
    IFACEMETHODIMP GetGroupByProperty(PROPERTYKEY *pkey, BOOL *pfGroupAscending)
    {
        // 我们这一侧没有"分组"语义：列是 BTH 合成属性，按它们分组会把所有项落进
        // 「(未指定)」那个可折叠分组（用户报的现场之一）。这里明确回答"不分组"，
        // Explorer 就不再用 bag 里那份历史分组状态覆盖视图；视图模式仍按每个文件夹
        // 持久化的选择走（见 GetViewMode 的注释）。
        if (!pkey || !pfGroupAscending) return E_POINTER;
        pkey->fmtid = GUID_NULL;
        pkey->pid = 0;
        *pfGroupAscending = FALSE;
        ErfProbeLog(L"[VIEW] GetGroupByProperty 被问到 -> 不分组（GUID_NULL）");
        return S_OK;
    }
    // Default logical view mode (settings: "DefaultViewMode" under
    // HKCU\Software\ExplorerRemoteFs; values icons|list|details|tiles|content).
    // Returns the folder's default view for the FIRST time a view is created;
    // once the user picks a view, Explorer persists that choice per folder.
    IFACEMETHODIMP GetViewMode(FOLDERLOGICALVIEWMODE *plvm)
    {
        if (!plvm) return E_POINTER;
        *plvm = ReadDefaultViewMode();
        ErfProbeLog(L"[VIEW] GetViewMode 被问到 -> %d（同一次建视图没出现这行 = Explorer 用的是本文件夹的 bag 状态）", (int)*plvm);
        return S_OK;
    }
    IFACEMETHODIMP GetIconSize(UINT * /* puIconSize */)
        { return E_NOTIMPL; }

    IFACEMETHODIMP GetFolderFlags(FOLDERFLAGS *pfolderMask, FOLDERFLAGS *pfolderFlags);

    IFACEMETHODIMP GetSortColumns(SORTCOLUMN * /* rgSortColumns */, UINT /* cColumnsIn */, UINT * /* pcColumnsOut */)
        { return E_NOTIMPL; }
    IFACEMETHODIMP GetGroupSubsetCount(UINT * /* pcVisibleRows */)
        { return E_NOTIMPL; }

private:
    ~CFolderViewCB() { };
    long _cRef;
};

// IFolderViewSettings
IFACEMETHODIMP CFolderViewCB::GetFolderFlags(FOLDERFLAGS *pfolderMask, FOLDERFLAGS *pfolderFlags)
{
    if (pfolderMask)
    {
        *pfolderMask = FWF_USESEARCHFOLDER;
    }

    if (pfolderFlags)
    {
        *pfolderFlags = FWF_USESEARCHFOLDER;
    }

    return S_OK;
}

HRESULT CFolderViewCB_CreateInstance(REFIID riid, void **ppv)
{
    *ppv = NULL;

    HRESULT hr = E_OUTOFMEMORY;
    CFolderViewCB *pfvcb = new (std::nothrow) CFolderViewCB();
    if (pfvcb)
    {
        hr = pfvcb->QueryInterface(riid, ppv);
        pfvcb->Release();
    }
    return hr;
}

