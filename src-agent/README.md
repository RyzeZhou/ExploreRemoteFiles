# erf-agent — ERF WSL 常驻元数据 agent（C2a）

双平面架构里的**元数据平面**（定稿见记忆库 ERF-2026-10-03-03 追加5）：
`\\wsl$`（9P）是内容与打开平面——单文件传输、双击/open-with 永远走它；
本 agent 是元数据与小文件树平面——一过式 LIST（自带 POSIX）、STAT、DU，
消掉每次 wsl.exe 的 85-110ms 进程税与第二遍 find+stat。

agent 以 **root** 常驻在发行版内（全树 stat/chmod 不受阻），只听
`127.0.0.1`（WSL 侧 loopback），Windows 经 WSL 的 localhost 转发访问，
令牌是唯一准入凭证。agent 不可用自动降级 C1 两段式（Windows 侧探活+惰性
拉起），C2 是增量不是重写。

## 构建

发行版内（gcc 11+ 即可，零第三方依赖）：

```bash
cd /path/to/src-agent && make
```

musl 静态分发形态放 C2c（`make static`，musl-gcc 就绪后启用）。

## 协议（v1，换行终止的 UTF-8 文本行，TCP）

监听 `127.0.0.1:<port>`（默认 37373）。连接后客户端先发 VERSION，AUTH
通过后才能做数据操作；**一个连接只服务一个数据操作**（无状态语义，与
WSLSTAT/bridge 一致），客户端每次调用新开连接。

| 操作 | 请求 | 成功响应 | 失败 |
|---|---|---|---|
| VERSION | `VERSION` | `ERF-AGENT\t1\t<版本串>`（免令牌，探活用） | — |
| AUTH | `AUTH\t<令牌>` | `OK` | `FAIL: bad token` 并断开 |
| STAT | `STAT` + `/<path>` | `POSIX\t<mode10>\t<owner>\t<group>\t<完整路径>` ×n + `WSLSTAT-END` | `FAIL: ...` |
| LIST | `LIST` + `/<path>` | `ITEM\t<mode>\t<mtime>\t<size>\t<owner>\t<group>\t<isdir>\t<issymlink>\t<dirpath>\t<name>\t<uid>\t<gid>\t-1` ×n + `ITEMS-END` | `FAIL: ...` |
| DU | `DU` + `/<path>` | `DU\t<文件数>\t<目录数>\t<du -sb字节>\t<大小>\t<占用空间>\t<实际占用>` + `DU-END` | `FAIL: ...` |

- LIST 的 ITEM 行与 bridge `BuildListingAsync` **逐列同构**（13 列，第 13 列
  时区偏移恒为 -1 未探测）；STAT 与 bridge 的 WSLSTAT 逐列同构——Windows 侧
  解析器零新增。
- `mode` 为 10 字符 ls 串（与 `stat -c %A` 一致，含 suid/sgid/sticky 位）。
- mtime 为 epoch 秒（UTC）；offset -1 = 未探测（与 bridge 语义一致）。
- owner/group：getpwuid_r/getgrgid_r 查名，查不到回退十进制数字串
  （与 `stat -c %U` 口径一致）；连接级缓存。
- 名字含 `\t`/`\n`/`\r` 的条目**跳过并记日志**（行协议不可转义，bridge 同样
  不转义；跳过优于污染整批）。
- DU 口径（v2，7 列；老客户端按位置读前 3 列不受影响）：
  - `文件数` = 普通文件数；`目录数` = 子目录数（不含根，Explorer「M 个文件夹」口径）；
  - `du -sb字节` = `du -sb <path>`：含根目录自身、symlink 自身大小计入但不跟随、
    硬链接按 (dev,ino) 去重（C2a 验收第 4 条对账用这个）；
  - `大小` = Σ 普通文件 st_size **不去重**（Explorer「大小」口径，每个硬链接名字各算一次）；
  - `占用空间` = Σ 普通文件 st_blocks×512 **不去重**（Explorer「占用空间」口径：
    分配块、块取整与稀疏文件如实）；
  - `实际占用` = 同「占用空间」但硬链接去重（du 家族口径）；
  - 三个扩展口径都只数普通文件，目录 inode 与 symlink 不掺和；
  - 对**普通文件**做 DU 返回单条目统计（files=1/dirs=0，大小=占用=st_blocks 口径）；
    symlink 与其他非常规路径报 FAIL。

## 运行

```
erf-agent --daemon [--port 37373] [--token-file /opt/erf/token]
          [--log-file /opt/erf/agent.log] [--idle-exit SEC] [--foreground]
```

- `--daemon`：**先 bind 再 fork**（父进程立即退出，子进程继承监听 fd）——
  boot 行即刻返回，且可重入检查一次定案；`[boot] command` 场景必须用它。
- 可重入：端口已被**存活** agent 占用时，探活（VERSION 握手）确认后退出 0；
  端口被占用但探活不通 → 报错退出 1。
- 令牌：启动时从 `--token-file` 读入内存（须存在且非空，否则拒绝启动）。
  AUTH 用常数时间比较。
- 每连接 fork 一个子进程处理，父进程 accept + 收割；连接收发超时 600s。
- `--idle-exit SEC`：空闲自退（0=不退，默认关）。注意 agent 常驻会让 WSL
  VM 不再 idle 回收（vmmem 百 MB 级驻留）——C2a 默认不退，C2c 调优。

## 安装 / 自启（install-agent.ps1 摘要）

- 位置 `/opt/erf/`（root 属主 755，默认用户不可写防提权）。
- 注入走 `wsl.exe -u root` stdin 管道 + base64（二进制安全，不依赖 /mnt/c）。
- 令牌安装时生成（32 字节随机 → hex）：Linux 侧 `/opt/erf/token`（600 root），
  Windows 侧 `%APPDATA%\ExplorerRemoteFs\wsl-agent-<发行版>.token`。
- 自启主机制 = `/etc/wsl.conf` `[boot] command` **合并式追加**（已有 command
  则 `;` 链接、已含本 agent 则幂等跳过，改前备份 `wsl.conf.erf.bak`，绝不整
  文件覆盖）；Windows 侧探活失败 → `wsl -d X -u root /opt/erf/erf-agent --daemon`
  惰性拉起 = 兜底（发行版被 kill 后重进自动恢复）。
- 多发行版 = 每发行版一份注入 + 各自 conf 行 + 各自 token。

## 安全模型

- 暴露面 = WSL 内 127.0.0.1 + WSL localhost 转发（Windows 本机可达）；令牌
  在 Windows 侧存当前用户配置目录——同 Windows 用户的其他进程可读，跨用户
  不可达（与凭据管理器同边界）。
- root 运行 = 全树 POSIX 能力的前提；对 /mnt/c 的写入能力等同当前 Windows
  用户（WSL 内 root ≠ Windows 管理员）。
- 认证失败即断开；数据操作要求绝对路径；行协议无内存 unsafe 解析
  （手写切分，长度封顶）。

## C2b / C2c（不在本批）

- C2b：树传输流（tar 式双向、保 owner/mode；上传建文件不再丢元数据）。
- C2c：空闲自退调优、多发行版批量、安装器集成、HvSocket 加固
  （HcsEnumerateComputeSystems 拿 VM GUID）、musl 静态分发。
