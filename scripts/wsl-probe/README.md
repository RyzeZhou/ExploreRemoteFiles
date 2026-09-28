# WSL 通道探测（ERF Beta · 阶段 C 前置）

决定 ERF 的「本机 WSL」站点该走哪条通道。

> ⚠ **必须在 Windows 主机上跑。** 如果 ERF 装在虚拟机里、WSL 是通过转发端口访问的，
> 这个问题根本不成立 —— 那边 WSL 就是货真价实的远程文件系统，"本地直通"无从谈起。

## 怎么跑

```powershell
# 推荐 PowerShell 7.3+（原因见下方「元数据那一问」）
pwsh -NoProfile -ExecutionPolicy Bypass -File probe-wsl.ps1 -Distro Ubuntu

# 只有 Windows 自带的 5.1 也能跑，但测不了 GetUnixFileMode
powershell -NoProfile -ExecutionPolicy Bypass -File probe-wsl.ps1
```

参数：`-Distro`（默认取 `wsl -l -q` 的第一个）、`-FileCount`（默认 1000）、`-BigFileMB`（默认 64）。

它会在 WSL 的 `/tmp` 下建一个临时目录做样本，**结束时自动删除**，不碰任何已有文件。
结果同时打印到终端、并写成 `wsl-probe-<时间戳>.md`。

## 测哪三条路

| | 通道 | 它回答的问题 |
|---|---|---|
| **A** | `\\wsl$`（9P over VMBus） | Windows 侧能不能看到真的 POSIX 元数据？快不快？ |
| **B** | `AF_HYPERV` / `AF_VSOCK` | 能不能自建协议跑在 VM 总线上（本次只做能力探测） |
| **C** | `wsl.exe` 子进程 | 每次调用的固定开销是多少？够不够格做"一次调用拿整个目录"？ |

## 元数据那一问（最关键）

ERF 的核心卖点是 `rwxr-xr-x` / owner / group / chmod。9P 的 `stat` 消息**协议层面是带**这些的，
但 `\\wsl$` 在 Windows 侧要经过一层重定向器翻译成 Win32 文件 API —— **那一层可能把它们丢掉**。

脚本用三个角度交叉验证：

1. `File.GetUnixFileMode()` —— **需要 PowerShell 7.3+ / .NET 7+**，这是决定性的那个测试
2. `Get-Acl` —— 如果所有文件都是同一个"属主完全控制"，说明 Unix 模式根本没映射过来
3. `wsl -- stat -c '%a %U %G'` —— 作为**真值**对照

## 结论怎么读

| 探测结果 | 走哪条路 |
|---|---|
| `GetUnixFileMode` 返回的值与 TRUTH 一致 | **纯直通**：内容 + 元数据都走 `\\wsl$` |
| 元数据拿不到，但 `wsl.exe` 够快 | **混合**：内容走 `\\wsl$`，元数据走 `wsl.exe -- stat` |
| 两者都不行 | 放弃直通，退成"WSL 站点免缓存 / 长 TTL"的保守优化 |

另外 `wsl.exe -- true` 的中位延迟**决定 C 路能不能用**：如果是几十毫秒，
就必须做**常驻 agent**，不能每个操作开一个进程。

还有一条值得一并看：脚本最后测了 `stat -c ... *` 一次调用返回整个目录的元数据。
**如果一次调用能拿全目录，C 路就是"每个目录一个往返"** —— 这正是要设计的形态。

## 实测记录（2026-09-28，开发机 VM）

在**没有 WSL** 的环境（`wsl.exe` 存在但无发行版）验证脚本的健壮性，
顺带修掉四个实测暴露的真问题 —— 其中第 4 个最隐蔽，是**我自己实现错了**：

1. **`WSL_UTF8=1` 在 Win10 19045 上不生效** —— 输出仍是 UTF-16LE，中文全是乱码。
   改为临时切换 `[Console]::OutputEncoding` 再调用，中文帮助文本立刻可读。
2. **乱码把帮助文本第一行当成了发行版名** → 构造出非法 UNC 路径、后面全线失败。
   加了发行版名格式校验（`^[A-Za-z0-9][A-Za-z0-9._\-]*$`），校验不过就明确报"没有可用发行版"。
3. **`Test-Path` 对非法路径抛的是参数绑定错误** —— `-ErrorAction` 压不住，
   外面的 `try/catch` 也不可靠（实测错误照样打到 stderr）。
   新增 `Test-PathSafe`：先校验非法字符，再碰文件系统。
4. **`wsl.exe` 一个名字两副面孔，两种输出编码** —— 这才是"修完还乱码"的真凶：
   - **管理类命令**（`--list` / `--status` / `--version` / `--help`）由 wsl.exe 自己打印，**UTF-16LE**
   - **`wsl -d X -- <命令>`** 把 Linux 子进程的字节**原样透传**，那些是 **UTF-8**

   PowerShell 用 `[Console]::OutputEncoding` **一个设置**解码外部输出，
   所以一刀切必然弄坏其中一种。现在按调用类型分别选解码器（`WslRaw` = UTF-16，`Wsl` = UTF-8）。

   实测证据（同一段 UTF-8 中文，只换解码器）：

   ```
   按 GBK/936 解码  ->  zhongwen-ceshi 涓枃娴嬭瘯 ABC    （乱码）
   按 UTF-8 解码    ->  zhongwen-ceshi 中文测试 ABC     （正确）
   ```

> **给将来的自己**：PS 里读外部程序的输出，先问一句"这个程序的 stdout 到底是谁写的"。
> 程序自己写的是它自己的编码，程序转发子进程的是子进程的编码 —— **同一个 exe 可以两种都是**。
