/*
 * erf-agent — ERF WSL 常驻元数据 agent（C2a）
 *
 * 双平面架构里的「元数据平面」：\\wsl$（9P）负责内容与打开，本 agent 负责
 * 一次性带 POSIX 元数据的 LIST、STAT 与 DU 统计，消掉每次 wsl.exe 的
 * 85-110ms 进程税与第二遍 find+stat。协议操作与响应格式对齐 bridge 既有
 * 解析器（ITEM 13 列 / POSIX 行 / FAIL: 前缀），Windows 侧解析零新增。
 *
 * 运行模型：
 *   - 缺省只监听 127.0.0.1（mirrored 网络模式下 Windows 经 localhost 就到得了）。
 *     **但 WSL2 默认的 NAT 模式下这条不够**：Windows 的 localhost 转发落到的是
 *     发行版的 eth0 地址，够不到发行版内的 loopback —— 那种环境要 `--bind all`
 *     （此时唯一门槛是下面的 AUTH 令牌）。
 *   - VERSION 免令牌（探活/握手）；AUTH 通过令牌校验后才服务数据操作。
 *   - fork-per-connection：每连接一个子进程，父进程 accept+收割，无线程。
 *   - --daemon 自守护：先 bind（可重入检查），fork 后父进程立即退出，
 *     子进程继承监听 fd —— boot 行即刻返回。
 *   - 可重入：端口已被存活 agent 占用时探活确认后干净退出 0。
 *
 * 构建：cc -O2 -Wall -Wextra -std=c11 -D_GNU_SOURCE -D_FILE_OFFSET_BITS=64
 *       （见 Makefile）
 */

#include <arpa/inet.h>
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <grp.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <poll.h>
#include <pwd.h>
#include <signal.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/types.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

#define AGENT_PROTO_VERSION   1
#define AGENT_VERSION_STRING  "0.1-c2a"

#define DEFAULT_PORT          37373
#define DEFAULT_TOKEN_FILE    "/opt/erf/token"
#define DEFAULT_LOG_FILE      "/opt/erf/agent.log"

#define LINE_MAX_LEN          8192
#define PATH_BUF_LEN          4096
#define NAME_CACHE_MAX        8192
#define LOG_MAX_SIZE          (1024 * 1024)
#define CONN_TIMEOUT_SEC      600      /* 单连接收发超时（DU 大树用得上） */
#define REENTRANT_PROBE_MS    1500

/* ── 日志 ──────────────────────────────────────────────────────────────── */

static FILE *g_log = NULL;
static int   g_log_stderr = 0;

static void log_msg(const char *fmt, ...)
{
    if (!g_log && !g_log_stderr) return;
    char ts[32];
    time_t now = time(NULL);
    struct tm tmv;
    localtime_r(&now, &tmv);
    strftime(ts, sizeof(ts), "%Y-%m-%d %H:%M:%S", &tmv);

    char body[1024];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(body, sizeof(body), fmt, ap);
    va_end(ap);

    if (g_log) fprintf(g_log, "%s [%ld] %s\n", ts, (long)getpid(), body);
    if (g_log_stderr) fprintf(stderr, "%s [%ld] %s\n", ts, (long)getpid(), body);
    if (g_log) fflush(g_log);
}

static void log_open(const char *path)
{
    /* 超 1MB 直接截断：agent 日志只做诊断，不值得轮转。 */
    struct stat st;
    if (stat(path, &st) == 0 && st.st_size > LOG_MAX_SIZE)
        if (truncate(path, 0) != 0) { }  /* 同上 */
    g_log = fopen(path, "a");
    if (g_log) setvbuf(g_log, NULL, _IOLBF, 0);
}

/* ── 基础 IO ──────────────────────────────────────────────────────────── */

static int write_all(int fd, const char *buf, size_t len)
{
    while (len > 0) {
        ssize_t n = write(fd, buf, len);
        if (n < 0) {
            if (errno == EINTR) continue;
            return -1;
        }
        buf += n;
        len -= (size_t)n;
    }
    return 0;
}

static int write_line(int fd, const char *s)
{
    size_t len = strlen(s);
    char tmp[LINE_MAX_LEN + 2];
    if (len > LINE_MAX_LEN) return -1;
    memcpy(tmp, s, len);
    tmp[len++] = '\n';
    return write_all(fd, tmp, len);
}

/* 行读取：\n 终止、去 \r、超长/EOF 返回 NULL（conn 已坏/对端违约）。 */
typedef struct {
    int    fd;
    char   buf[LINE_MAX_LEN];
    size_t len;
    size_t pos;
    int    eof;
} line_reader_t;

static char *read_line(line_reader_t *r)
{
    size_t out = 0;
    static char line[LINE_MAX_LEN];   /* fork-per-conn，单线程使用，无共享 */
    for (;;) {
        if (r->pos < r->len) {
            char c = r->buf[r->pos++];
            if (c == '\n') {
                if (out > 0 && line[out - 1] == '\r') out--;
                line[out] = '\0';
                return line;
            }
            if (out + 1 >= LINE_MAX_LEN) { errno = EMSGSIZE; return NULL; }
            line[out++] = c;
            continue;
        }
        if (r->eof) { errno = ECONNRESET; return NULL; }
        ssize_t n = read(r->fd, r->buf, sizeof(r->buf));
        if (n < 0) {
            if (errno == EINTR) continue;
            return NULL;
        }
        if (n == 0) { r->eof = 1; continue; }
        r->len = (size_t)n;
        r->pos = 0;
    }
}

/* ── 令牌校验（常数时间） ─────────────────────────────────────────────── */

static char g_token[256];
static size_t g_token_len;

static int token_load(const char *path)
{
    FILE *f = fopen(path, "r");
    if (!f) return -1;
    size_t n = fread(g_token, 1, sizeof(g_token) - 1, f);
    fclose(f);
    while (n > 0 && (g_token[n - 1] == '\n' || g_token[n - 1] == '\r' ||
                     g_token[n - 1] == ' '  || g_token[n - 1] == '\t'))
        n--;
    g_token[n] = '\0';
    g_token_len = n;
    return (n > 0) ? 0 : -1;
}

static int token_verify(const char *given)
{
    if (!given) return 0;
    size_t glen = strlen(given);
    size_t n = glen > g_token_len ? glen : g_token_len;
    unsigned char diff = (unsigned char)(glen ^ g_token_len);
    for (size_t i = 0; i < n; i++) {
        unsigned char a = (unsigned char)(i < glen ? given[i] : 0);
        unsigned char b = (unsigned char)(i < g_token_len ? g_token[i] : 0);
        diff |= a ^ b;
    }
    return diff == 0;
}

/* ── uid/gid → 名字缓存 ──────────────────────────────────────────────── */

typedef struct {
    long         key;
    unsigned long stamp;   /* 0 = 空槽 */
    char         name[256];
} id_name_t;

static id_name_t g_uid_cache[NAME_CACHE_MAX];
static id_name_t g_gid_cache[NAME_CACHE_MAX];
static size_t    g_uid_cache_used, g_gid_cache_used;

static unsigned long id_hash(long key)
{
    unsigned long h = (unsigned long)key * 2654435761UL;
    return h % NAME_CACHE_MAX;
}

static const char *uid_name(long uid)
{
    unsigned long h = id_hash(uid);
    for (int probe = 0; probe < 16; probe++) {
        id_name_t *slot = &g_uid_cache[(h + probe) % NAME_CACHE_MAX];
        if (slot->stamp == 0) {
            if (g_uid_cache_used >= NAME_CACHE_MAX - 1) return NULL;
            char buf[2048];
            struct passwd pwd, *res = NULL;
            if (getpwuid_r((uid_t)uid, &pwd, buf, sizeof(buf), &res) != 0 || !res)
                snprintf(slot->name, sizeof(slot->name), "%ld", uid);
            else
                snprintf(slot->name, sizeof(slot->name), "%s", res->pw_name);
            slot->key = uid;
            slot->stamp = ++g_uid_cache_used;
            return slot->name;
        }
        if (slot->key == uid) return slot->name;
    }
    return NULL;
}

static const char *gid_name(long gid)
{
    unsigned long h = id_hash(gid);
    for (int probe = 0; probe < 16; probe++) {
        id_name_t *slot = &g_gid_cache[(h + probe) % NAME_CACHE_MAX];
        if (slot->stamp == 0) {
            if (g_gid_cache_used >= NAME_CACHE_MAX - 1) return NULL;
            char buf[2048];
            struct group grp, *res = NULL;
            if (getgrgid_r((gid_t)gid, &grp, buf, sizeof(buf), &res) != 0 || !res)
                snprintf(slot->name, sizeof(slot->name), "%ld", gid);
            else
                snprintf(slot->name, sizeof(slot->name), "%s", res->gr_name);
            slot->key = gid;
            slot->stamp = ++g_gid_cache_used;
            return slot->name;
        }
        if (slot->key == gid) return slot->name;
    }
    return NULL;
}

/* ── mode → 10 字符 ls 串（与 stat -c %A 一致） ───────────────────────── */

static void mode_string(mode_t m, char out[11])
{
    out[0] = S_ISREG(m)  ? '-' :
             S_ISDIR(m)  ? 'd' :
             S_ISLNK(m)  ? 'l' :
             S_ISCHR(m)  ? 'c' :
             S_ISBLK(m)  ? 'b' :
             S_ISFIFO(m) ? 'p' :
             S_ISSOCK(m) ? 's' : '?';
    static const char *rwx[] = { "---", "--x", "-w-", "-wx", "r--", "r-x", "rw-", "rwx" };
    memcpy(&out[1], rwx[(m >> 6) & 7], 3);
    memcpy(&out[4], rwx[(m >> 3) & 7], 3);
    memcpy(&out[7], rwx[m & 7], 3);
    if (m & S_ISUID) out[3] = (m & 0100) ? 's' : 'S';
    if (m & S_ISGID) out[6] = (m & 0010) ? 's' : 'S';
    if (m & S_ISVTX) out[9] = (m & 0001) ? 't' : 'T';
    out[10] = '\0';
}

/* 名字含 \t/\n 会破坏行协议（bridge 同样不转义）——跳过并记日志，绝不污染整批。 */
static int name_clean(const char *name)
{
    for (const char *p = name; *p; p++)
        if (*p == '\t' || *p == '\n' || *p == '\r') return 0;
    return 1;
}

/* ── LIST / STAT：单层目录，readdir + fstatat 一过式 ──────────────────── */

typedef enum { EMIT_ITEM, EMIT_POSIX } emit_mode_t;

/* 写一行 POSIX 元数据（LIST 与 STAT 共用取数逻辑）。返回 0 成功。 */
static int emit_entry(int fd, emit_mode_t mode, const char *dirpath,
                      const char *name, const struct stat *st)
{
    char modebuf[11];
    mode_string(st->st_mode, modebuf);
    const char *owner = uid_name((long)st->st_uid);
    const char *group = gid_name((long)st->st_gid);
    char obuf[32];
    if (!owner) { snprintf(obuf, sizeof(obuf), "%ld", (long)st->st_uid); owner = obuf; }
    char gbuf[32];
    if (!group) { snprintf(gbuf, sizeof(gbuf), "%ld", (long)st->st_gid); group = gbuf; }

    if (mode == EMIT_POSIX) {
        char full[PATH_BUF_LEN * 2];
        snprintf(full, sizeof(full), "%s%s%s", dirpath,
                 strcmp(dirpath, "/") == 0 ? "" : "/", name);
        char line[PATH_BUF_LEN * 2 + 512];
        snprintf(line, sizeof(line), "POSIX\t%s\t%s\t%s\t%s",
                 modebuf, owner, group, full);
        return write_line(fd, line);
    }

    /* ITEM 13 列，与 bridge BuildListingAsync 完全同构：
     * ITEM \t mode \t mtime \t size \t owner \t group \t isdir \t issymlink
     *      \t dirpath \t name \t uid \t gid \t offset(-1 未探测)          */
    long long mtime = (long long)st->st_mtim.tv_sec;
    int isdir = S_ISDIR(st->st_mode) ? 1 : 0;
    if (S_ISLNK(st->st_mode))
    {
        /* 链接的目录性要**跟随目标**：上面那份 st 是 AT_SYMLINK_NOFOLLOW 拿的，
           不跟随的话"链接指向目录"在列里就是个没有扩展名的普通文件 —— 没有
           SFGAO_FOLDER、类型走文件分支、图标按扩展名查（Explorer 与 WinSCP 都是
           "链接到目录就当目录、能双击进去"）。
           只改 isdir：mode 仍是链接自己的 lrwx…，issymlink 仍是 1。
           删除侧不受影响 —— 递归删除计划按"issymlink 即叶子"处理，不会下钻进目标。
           断链时 stat 失败 → isdir 保持 0，当文件看，与 Windows 显示坏链接一致。 */
        char lfull[PATH_BUF_LEN * 2];
        snprintf(lfull, sizeof(lfull), "%s%s%s", dirpath,
                 strcmp(dirpath, "/") == 0 ? "" : "/", name);
        struct stat ts;
        if (stat(lfull, &ts) == 0) isdir = S_ISDIR(ts.st_mode) ? 1 : 0;
    }
    char line[PATH_BUF_LEN * 2 + 512];
    snprintf(line, sizeof(line),
             "ITEM\t%s\t%lld\t%lld\t%s\t%s\t%d\t%d\t%s\t%s\t%ld\t%ld\t-1",
             modebuf, mtime, (long long)st->st_size,
             owner, group,
             isdir,
             S_ISLNK(st->st_mode) ? 1 : 0,
             dirpath, name,
             (long)st->st_uid, (long)st->st_gid);
    return write_line(fd, line);
}

static void serve_listing(int fd, emit_mode_t mode, const char *path)
{
    DIR *d = opendir(path);
    if (!d) {
        char msg[PATH_BUF_LEN + 128];
        snprintf(msg, sizeof(msg), "FAIL: opendir %s: %s", path, strerror(errno));
        write_line(fd, msg);
        return;
    }
    struct dirent *de;
    int n = 0;
    while ((de = readdir(d)) != NULL) {
        if (strcmp(de->d_name, ".") == 0 || strcmp(de->d_name, "..") == 0) continue;
        if (!name_clean(de->d_name)) {
            log_msg("list: skipped control-char name under %s", path);
            continue;
        }
        struct stat st;
        if (fstatat(dirfd(d), de->d_name, &st, AT_SYMLINK_NOFOLLOW) != 0) {
            /* 竞态删除等瞬时错误：跳过该条目，不失败整批。 */
            continue;
        }
        if (emit_entry(fd, mode, path, de->d_name, &st) != 0) {
            closedir(d);
            return;   /* 对端断了 */
        }
        n++;
    }
    closedir(d);
    log_msg("listing %s mode=%s n=%d", path, mode == EMIT_POSIX ? "STAT" : "LIST", n);
    write_line(fd, mode == EMIT_POSIX ? "WSLSTAT-END" : "ITEMS-END");
}

/* ── DU：递归统计，不跟随 symlink，硬链接按 (dev,ino) 去重 ─────────────── */

typedef struct {
    dev_t dev;
    ino_t ino;
} devino_t;

typedef struct {
    devino_t *slots;
    size_t    cap;
    size_t    used;
} seen_set_t;

static unsigned long devino_hash(devino_t k)
{
    unsigned long h = (unsigned long)k.dev * 33UL ^ (unsigned long)k.ino;
    h = (h ^ (h >> 16)) * 2654435761UL;
    return h;
}

static int seen_set_init(seen_set_t *s, size_t cap)
{
    s->slots = calloc(cap, sizeof(devino_t));
    if (!s->slots) return -1;
    s->cap = cap;
    s->used = 0;
    return 0;
}

/* 返回 1=已存在；0=新插入；-1=表满（之后放弃去重，宁多勿漏）。 */
static int seen_set_test_add(seen_set_t *s, dev_t dev, ino_t ino)
{
    if (s->used * 2 >= s->cap) return -1;
    size_t mask = s->cap - 1;
    size_t h = devino_hash((devino_t){dev, ino}) & mask;
    for (size_t probe = 0; probe < s->cap; probe++) {
        devino_t *slot = &s->slots[(h + probe) & mask];
        if (slot->ino == 0 && slot->dev == 0) {
            slot->dev = dev;
            slot->ino = ino;
            s->used++;
            return 0;
        }
        if (slot->dev == dev && slot->ino == ino) return 1;
    }
    return -1;
}

typedef struct {
    DIR       *dir;
    size_t     path_len;   /* 该层目录路径在共享 pathbuf 里的长度 */
} du_frame_t;

/* 逐层路径累积（避免每层拼接整串）：pathbuf 是全局共享的工作缓冲。 */
static char        g_pathbuf[PATH_BUF_LEN];
static size_t      g_pathlen;
static seen_set_t  g_seen;
static long long   du_files, du_dirs, du_bytes;
static long        du_skipped;
/* 属性页「大小统计」页（C2a 追加）的三个扩展口径：
 *   du_size_files  大小     = Σ 普通文件 st_size，**不去重**（Explorer「大小」
 *                            口径：每个硬链接名字各算一次）
 *   du_alloc_files 占用空间 = Σ 普通文件 st_blocks×512，**不去重**（Explorer
 *                            「占用空间」口径：分配块、块取整与稀疏文件如实）
 *   du_alloc_dedup 实际占用 = 同上但按 (dev,ino) **去重**（du 家族口径）
 * 三者都只数普通文件——目录 inode 与 symlink 不掺和，口径纯净可对账。 */
static long long   du_size_files, du_alloc_files, du_alloc_dedup;

static int du_walk(int fd, const struct stat *root_st)
{
    /* 根目录自身计入 bytes（du -sb 口径，见 README）。 */
    du_bytes += (long long)root_st->st_size;
    du_dirs = 0;   /* 不含根（Explorer「M 个文件夹」口径） */

    size_t cap = 64;
    du_frame_t *stack = malloc(cap * sizeof(du_frame_t));
    if (!stack) return -1;
    size_t depth = 0;

    DIR *d = opendir(g_pathbuf);
    if (!d) { free(stack); return -1; }
    stack[depth].dir = d;
    stack[depth].path_len = g_pathlen;
    depth++;

    while (depth > 0) {
        du_frame_t *frame = &stack[depth - 1];
        struct dirent *de = readdir(frame->dir);
        if (!de) {
            closedir(frame->dir);
            depth--;
            g_pathlen = depth > 0 ? stack[depth - 1].path_len : 0;
            g_pathbuf[g_pathlen] = '\0';
            continue;
        }
        const char *name = de->d_name;
        if (strcmp(name, ".") == 0 || strcmp(name, "..") == 0) continue;
        if (!name_clean(name)) { du_skipped++; continue; }

        size_t nl = strlen(name);
        if (g_pathlen + 1 + nl + 1 > PATH_BUF_LEN) { du_skipped++; continue; }

        int is_root = (g_pathlen == 1 && g_pathbuf[0] == '/');
        if (!is_root) { g_pathbuf[g_pathlen] = '/'; }
        memcpy(g_pathbuf + g_pathlen + (is_root ? 0 : 1), name, nl + 1);
        size_t child_len = g_pathlen + (is_root ? 0 : 1) + nl;

        struct stat st;
        if (lstat(g_pathbuf, &st) != 0) { du_skipped++; continue; }

        if (S_ISDIR(st.st_mode)) {
            du_dirs++;
            du_bytes += (long long)st.st_size;
            if (depth >= cap) {
                size_t ncap = cap * 2;
                du_frame_t *ns = realloc(stack, ncap * sizeof(du_frame_t));
                if (!ns) { du_skipped++; continue; }
                stack = ns;
                cap = ncap;
            }
            DIR *cd = opendir(g_pathbuf);
            if (!cd) { du_skipped++; continue; }
            stack[depth].dir = cd;
            stack[depth].path_len = child_len;
            depth++;
            g_pathlen = child_len;
            continue;
        }

        if (S_ISREG(st.st_mode)) {
            /* 硬链接去重；表满后放弃去重（宁多勿漏），计数照常。 */
            int seen = seen_set_test_add(&g_seen, st.st_dev, st.st_ino);
            /* Windows 口径：每个名字都算，不去重。 */
            du_size_files += (long long)st.st_size;
            du_alloc_files += (long long)st.st_blocks * 512;
            if (seen == 1) continue;                    /* 硬链接重复名字：去重口径跳过 */
            du_files++;
            du_bytes += (long long)st.st_size;
            du_alloc_dedup += (long long)st.st_blocks * 512;
        } else if (S_ISLNK(st.st_mode)) {
            /* du -sb 口径：symlink 自身大小计入、不跟随。 */
            du_bytes += (long long)st.st_size;
        }
        (void)fd;
    }
    free(stack);
    return 0;
}

static void serve_du(int fd, const char *path)
{
    struct stat root_st;
    if (lstat(path, &root_st) != 0) {
        char msg[PATH_BUF_LEN + 128];
        snprintf(msg, sizeof(msg), "FAIL: du %s: %s", path, strerror(errno));
        write_line(fd, msg);
        return;
    }
    /* 普通文件：单条目统计（属性页对文件也能给出大小/占用，计数自然为 1/0）。 */
    if (S_ISREG(root_st.st_mode)) {
        long long alloc = (long long)root_st.st_blocks * 512;
        char line[512];
        snprintf(line, sizeof(line), "DU\t1\t0\t%lld\t%lld\t%lld\t%lld",
                 (long long)root_st.st_size,
                 (long long)root_st.st_size, alloc, alloc);
        write_line(fd, line);
        write_line(fd, "DU-END");
        return;
    }
    if (!S_ISDIR(root_st.st_mode)) {
        char msg[PATH_BUF_LEN + 128];
        snprintf(msg, sizeof(msg), "FAIL: du %s: not a directory", path);
        write_line(fd, msg);
        return;
    }
    if (seen_set_init(&g_seen, 1 << 16) != 0) {
        write_line(fd, "FAIL: du: out of memory");
        return;
    }
    snprintf(g_pathbuf, sizeof(g_pathbuf), "%s", path);
    g_pathlen = strlen(g_pathbuf);
    while (g_pathlen > 1 && g_pathbuf[g_pathlen - 1] == '/')
        g_pathbuf[--g_pathlen] = '\0';
    du_files = du_dirs = du_bytes = 0;
    du_size_files = du_alloc_files = du_alloc_dedup = 0;
    du_skipped = 0;

    int rc = du_walk(fd, &root_st);
    free(g_seen.slots);
    g_seen.slots = NULL;
    if (rc != 0) {
        write_line(fd, "FAIL: du: traversal failed");
        return;
    }
    log_msg("du %s files=%lld dirs=%lld bytes=%lld size=%lld alloc=%lld dedup=%lld skipped=%ld",
            path, du_files, du_dirs, du_bytes, du_size_files, du_alloc_files,
            du_alloc_dedup, du_skipped);
    /* v2 响应：前 3 列与 v1 完全一致（files/dirs/du -sb 字节），后 3 列是
     * 属性页大小统计的扩展口径（见 du_walk 上的注释）。老客户端按位置读
     * 前 3 列不受影响。 */
    char line[512];
    snprintf(line, sizeof(line), "DU\t%lld\t%lld\t%lld\t%lld\t%lld\t%lld",
             du_files, du_dirs, du_bytes, du_size_files, du_alloc_files, du_alloc_dedup);
    write_line(fd, line);
    write_line(fd, "DU-END");
}

/* ── 单连接处理 ───────────────────────────────────────────────────────── */

static void handle_conn(int fd)
{
    struct timeval tv = { .tv_sec = CONN_TIMEOUT_SEC, .tv_usec = 0 };
    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof(tv));
    setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, sizeof(tv));
    int one = 1;
    setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &one, sizeof(one));

    line_reader_t r = { .fd = fd };
    int authed = 0;

    for (;;) {
        char *line = read_line(&r);
        if (!line) return;   /* EOF/超时/违约 */
        if (line[0] == '\0') continue;

        if (strcmp(line, "VERSION") == 0) {
            char v[64];
            snprintf(v, sizeof(v), "ERF-AGENT\t%d\t%s", AGENT_PROTO_VERSION, AGENT_VERSION_STRING);
            if (write_line(fd, v) != 0) return;
            continue;
        }

        if (strncmp(line, "AUTH\t", 5) == 0) {
            if (token_verify(line + 5)) {
                authed = 1;
                if (write_line(fd, "OK") != 0) return;
                log_msg("auth ok");
            } else {
                log_msg("auth FAIL");
                write_line(fd, "FAIL: bad token");
                return;   /* 认证失败即断开 */
            }
            continue;
        }

        /* 数据操作：AUTH 之后才服务。请求 = op 行 + path 行。 */
        int is_stat = strcmp(line, "STAT") == 0;
        int is_list = strcmp(line, "LIST") == 0;
        int is_du   = strcmp(line, "DU") == 0;
        if (!is_stat && !is_list && !is_du) {
            write_line(fd, "FAIL: unknown op");
            return;
        }
        if (!authed) {
            write_line(fd, "FAIL: not authenticated");
            return;
        }
        char *path = read_line(&r);
        if (!path || path[0] != '/' || strlen(path) >= PATH_BUF_LEN) {
            write_line(fd, "FAIL: invalid path");
            return;
        }

        if (is_du) {
            serve_du(fd, path);
        } else {
            serve_listing(fd, is_stat ? EMIT_POSIX : EMIT_ITEM, path);
        }
        /* 一个连接只服务一个数据操作后即结束：Windows 侧每次调用新开连接
         * （无状态语义，与 WSLSTAT/bridge 一致），避免半包状态机。 */
        return;
    }
}

/* ── 监听与主循环 ─────────────────────────────────────────────────────── */

static volatile sig_atomic_t g_stop = 0;

static void on_term(int sig) { (void)sig; g_stop = 1; }

/* 探活：连接 + VERSION 握手，1=存活。 */
static int probe_alive(int port)
{
    int fd = socket(AF_INET, SOCK_STREAM, 0);
    if (fd < 0) return 0;
    struct timeval tv = { .tv_sec = REENTRANT_PROBE_MS / 1000, .tv_usec = 0 };
    setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, sizeof(tv));
    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof(tv));
    struct sockaddr_in sa = {0};
    sa.sin_family = AF_INET;
    sa.sin_port = htons((unsigned short)port);
    sa.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    if (connect(fd, (struct sockaddr *)&sa, sizeof(sa)) != 0) { close(fd); return 0; }
    static const char req[] = "VERSION\n";
    if (write_all(fd, req, sizeof(req) - 1) != 0) { close(fd); return 0; }
    char buf[128] = {0};
    ssize_t n = read(fd, buf, sizeof(buf) - 1);
    close(fd);
    return n > 0 && strncmp(buf, "ERF-AGENT\t", 10) == 0;
}

static int make_listener(int port, in_addr_t addr)
{
    int fd = socket(AF_INET, SOCK_STREAM, 0);
    if (fd < 0) return -1;
    int one = 1;
    setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &one, sizeof(one));
    struct sockaddr_in sa = {0};
    sa.sin_family = AF_INET;
    sa.sin_port = htons((unsigned short)port);
    sa.sin_addr.s_addr = addr;      /* 默认 INADDR_LOOPBACK；--bind all 才放开 */
    if (bind(fd, (struct sockaddr *)&sa, sizeof(sa)) != 0) {
        int e = errno;
        close(fd);
        errno = e;
        return -1;
    }
    if (listen(fd, 16) != 0) {
        int e = errno;
        close(fd);
        errno = e;
        return -1;
    }
    return fd;
}

static void usage(const char *argv0)
{
    fprintf(stderr,
        "erf-agent — ERF WSL 常驻元数据 agent\n"
        "用法: %s --daemon [--port N] [--token-file P] [--log-file P] "
        "[--idle-exit SEC] [--foreground]\n"
        "  --daemon        自守护（fork 后台，立即返回；先 bind 再 fork，可重入安全）\n"
        "  --port N        监听端口（默认 %d）\n"
        "  --bind A        监听地址：loopback（默认，只 127.0.0.1）/ all / 点分 IPv4\n"
        "                  WSL2 默认 NAT 网络模式下 Windows 走 localhost 转发到的是\n"
        "                  发行版 eth0，只绑 loopback 时 Windows 连不进来 → 用 --bind all\n"
        "  --token-file P  令牌文件（默认 %s，须存在且非空）\n"
        "  --log-file P    日志（默认 %s，>1MB 截断）\n"
        "  --idle-exit SEC 空闲自退秒数（0=不退，默认 0；C2c 调优项）\n"
        "  --foreground    前台运行（日志同时进 stderr）\n",
        argv0, DEFAULT_PORT, DEFAULT_TOKEN_FILE, DEFAULT_LOG_FILE);
}

int main(int argc, char **argv)
{
    int port = DEFAULT_PORT;
    const char *token_file = DEFAULT_TOKEN_FILE;
    const char *log_file = DEFAULT_LOG_FILE;
    const char *bind_spec = "loopback";
    int daemonize = 0, foreground = 0;
    long idle_exit_sec = 0;

    for (int i = 1; i < argc; i++) {
        const char *a = argv[i];
        if (strcmp(a, "--daemon") == 0) daemonize = 1;
        else if (strcmp(a, "--foreground") == 0) foreground = 1;
        else if (strcmp(a, "--port") == 0 && i + 1 < argc) port = atoi(argv[++i]);
        else if (strcmp(a, "--bind") == 0 && i + 1 < argc) bind_spec = argv[++i];
        else if (strcmp(a, "--token-file") == 0 && i + 1 < argc) token_file = argv[++i];
        else if (strcmp(a, "--log-file") == 0 && i + 1 < argc) log_file = argv[++i];
        else if (strcmp(a, "--idle-exit") == 0 && i + 1 < argc) idle_exit_sec = atol(argv[++i]);
        else if (strcmp(a, "--help") == 0 || strcmp(a, "-h") == 0) { usage(argv[0]); return 0; }
        else { fprintf(stderr, "unknown arg: %s\n", a); usage(argv[0]); return 2; }
    }

    /* 监听地址。默认 loopback 是安全边界，但 **WSL2 默认 NAT 网络模式下 Windows
       的 localhost 转发落到的是发行版的 eth0 地址**，只绑 127.0.0.1 时 Windows
       侧根本连不进来（mirrored 模式才通）—— 所以留一个 --bind all 给 NAT 用。
       放开之后唯一的门槛就是 AUTH 令牌（32 字节随机，两侧落盘）。 */
    in_addr_t bind_addr;
    if (strcmp(bind_spec, "loopback") == 0)      bind_addr = htonl(INADDR_LOOPBACK);
    else if (strcmp(bind_spec, "all") == 0)      bind_addr = htonl(INADDR_ANY);
    else {
        bind_addr = inet_addr(bind_spec);        /* 点分 IPv4：绑发行版的某一个口 */
        if (bind_addr == INADDR_NONE) {
            fprintf(stderr, "erf-agent: --bind 不认 '%s'（loopback / all / 点分 IPv4）\n", bind_spec);
            return 2;
        }
    }

    signal(SIGPIPE, SIG_IGN);
    signal(SIGTERM, on_term);
    signal(SIGINT, on_term);

    /* 令牌先于一切：没有令牌的 root 监听服务不允许存在。 */
    if (token_load(token_file) != 0) {
        fprintf(stderr, "erf-agent: cannot load token from %s: %s\n",
                token_file, strerror(errno));
        return 1;
    }

    /* 先 bind 再守护：可重入检查 + 端口归属一次定案，fork 只继承已就绪 fd。 */
    int listen_fd = make_listener(port, bind_addr);
    if (listen_fd < 0) {
        if (errno == EADDRINUSE) {
            if (probe_alive(port)) {
                fprintf(stderr, "erf-agent: already running on port %d, exiting\n", port);
                return 0;   /* 可重入：干净退出 0 */
            }
            fprintf(stderr, "erf-agent: port %d busy and no live agent\n", port);
            return 1;
        }
        fprintf(stderr, "erf-agent: bind port %d: %s\n", port, strerror(errno));
        return 1;
    }

    if (daemonize && !foreground) {
        pid_t pid = fork();
        if (pid < 0) { perror("fork"); return 1; }
        if (pid > 0) return 0;   /* 父进程立即退出（boot 行即刻返回） */
        setsid();
        signal(SIGHUP, SIG_IGN);
        pid = fork();
        if (pid < 0) _exit(1);
        if (pid > 0) _exit(0);
        if (chdir("/") != 0) { }   /* / 恒在；只为消 unused-result */
        int nul = open("/dev/null", O_RDWR);
        if (nul >= 0) { dup2(nul, 0); dup2(nul, 1); dup2(nul, 2); if (nul > 2) close(nul); }
    }
    g_log_stderr = foreground;
    log_open(log_file);
    log_msg("agent start port=%d bind=%s token=%s idle_exit=%ld proto=%d",
            port, bind_spec, token_file, idle_exit_sec, AGENT_PROTO_VERSION);

    time_t last_activity = time(NULL);

    while (!g_stop) {
        struct pollfd pfd = { .fd = listen_fd, .events = POLLIN };
        int pr = poll(&pfd, 1, 1000);
        if (pr < 0) { if (errno == EINTR) continue; break; }

        /* 收割子进程 */
        while (waitpid(-1, NULL, WNOHANG) > 0) {}

        if (pr == 0) {
            if (idle_exit_sec > 0 && time(NULL) - last_activity >= idle_exit_sec) {
                log_msg("idle exit after %lds", idle_exit_sec);
                break;
            }
            continue;
        }

        int conn = accept(listen_fd, NULL, NULL);
        if (conn < 0) continue;
        last_activity = time(NULL);

        pid_t pid = fork();
        if (pid < 0) { close(conn); continue; }   /* 负载过高：放弃本连接 */
        if (pid == 0) {
            close(listen_fd);
            handle_conn(conn);
            _exit(0);
        }
        close(conn);
    }

    log_msg("agent stop");
    close(listen_fd);
    return 0;
}
