# ERF Win11 主机验收清单（本轮：agent 接入 + 传输并发）

> VM 上 `\\wsl$` 不存在、wsl.exe 无发行版，所以这一轮**所有实测必须在 Win11 主机做**。
> VM 侧只做了编译验证（三个 .NET 项目 + Inno 脚本均编译通过）。
>
> 本轮提交：`0e35d38`（并发补齐）、`99723b9`（agent 可观测）、`5f9395e`（安装包）、
> `2350bbc`（并发设置）、`7321b88`（agent 接入）

---

## 阶段 0 · 构建与部署

三个项目已在 VM 编译通过，产物照旧走 `dist\Erf-0.1-Beta-Setup.exe`。

```powershell
# VM 侧：出包
powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1
powershell -ExecutionPolicy Bypass -File src-setup\build-inno.ps1
```

装完先确认**安装页多了一个勾选项**：「向 WSL 发行版注入 erf-agent 元数据加速
服务（需要 WSL，推荐；不勾也能正常使用）」。没配 wsl 站点时它**不出现**
（这是 `Check: HasWslSite` 的预期行为，不是 bug）。

---

## 阶段 1 · 手工注入 agent（先手工，别依赖安装器）

安装器那条命令是同一脚本，但手工跑能立刻看到输出、便于判断成败。

```powershell
wsl -l -q                                    # 记下发行版名（区分大小写）
cd <ERF安装目录>\wsl-agent
powershell -ExecutionPolicy Bypass -File install-agent.ps1 -Distro Ubuntu-22.04
```

**预期结尾**：`==> 完成：agent 已在 Ubuntu-22.04 内常驻（127.0.0.1:37373），Windows 探活通过`

若最后是 `WARNING 探活未通过`，先 `wsl --terminate <发行版>` 再重试——
localhost 转发可能要重启一次发行版才生效。

---

## 阶段 2 · agent 是否真的被用上了（**最关键，别跳过**）

之前"没感觉到变化"的根因就是：成功走 agent 时一声不吭，静默降级完全看不见。
本轮加了日志，现在能直接判定。

日志位置：`%LOCALAPPDATA%\ExplorerRemoteFs\`（找 ShellLog 那个文件）。

```powershell
Get-ChildItem "$env:LOCALAPPDATA\ExplorerRemoteFs" -Filter *.log
Select-String -Path "$env:LOCALAPPDATA\ExplorerRemoteFs\*.log" -Pattern "WSLAGENT" |
  Select-Object -Last 15
```

| 看到什么 | 含义 | 怎么办 |
|---|---|---|
| `[WSLAGENT] probe OK` + `LIST n=数字` | 走 agent 了 | 继续阶段 3 测速 |
| `probe MISS -> 降级 C1 两段式` | agent 没起来 | 令牌对不上 / 发行版没起，见下 |
| 两者都没有 | 没进 agent 路径 | 站点不是 wsl 类型，或没重新翻目录 |
| `LIST n=0` 但目录非空 | **解析有 bug** | 抓这条日志给我，是硬故障 |

`probe MISS` 的排查顺序：
1. 令牌两侧是否配对 —— Linux `/opt/erf/token`（600 root）与
   Windows `%APPDATA%\ExplorerRemoteFs\wsl-agent-<发行版>.token` 内容一致；
2. `wsl -d <名> -u root cat /opt/erf/token` 看得到吗；
3. `/etc/wsl.conf` 的 `[boot] command` 里有 `/opt/erf/erf-agent --daemon` 吗。

---

## 阶段 3 · 浏览路径提速是否可感知

对比**同一个目录**在 agent 装前 / 装后的进入速度：

- 翻到大目录（如十万文件那种）→ 装 agent 后应明显更快；
- 小目录 → 差别不大（本来就快，agent 省的是那 85-110ms 进程税）；
- **顺带确认 POSIX 列**：权限/所有者/组应该**首屏就有值**（不用等第二段补齐），
  这是 C2a 验收第 3 条。

若日志显示 `LIST n=` 正常但速度没变，把 `getr` 前后耗时各测一次给我。

---

## 阶段 4 · 传输并发（两个维度分别验）

先在设置里确认能改：客户端 → 设置 →「下载」页底部有两项
「每站点并发任务数」「批量内并发文件数」。

**测试 1 · 功能正确性**（先别调高，用默认 3 / 4）
- 拖一个含 20+ 小文件的目录上传 → 传输窗口的文件计数应平滑推进（不卡在某个数）；
- 故意让其中一个文件失败（比如目标下建一个同名只读目录）→ **其余文件仍应全部传完**，
  窗口最后显示"N file(s) failed"，不是整个失败；
- 传一半点暂停 → 应在**文件之间**停住，不是传完当前大文件才停。

**测试 2 · 提速是否真实**
同一批文件，对比三组：

| 设置 | 站点任务数 | 批量内文件数 | 预期 |
|---|---|---|---|
| A（保守） | 1 | 1 | 串行，基准 |
| B（默认） | 3 | 4 | 应明显快于 A |
| C（激进） | 6 | 12 | 可能更快，也可能触发服务端会话上限而**变慢或报错** |

> 测 C 时留意服务端是否报 `Max sessions` 之类错误 —— 那是 SSH 侧的限制，
> 不是 bug，把并发调回 B 即可。这条上限因服务器而异，别当产品缺陷。

**测试 3 · 取消语义**
传一半取消 → 应立刻停，且**已传完的文件保留**、`.rfs-part` 半截不留残留。

---

## 阶段 5 · 回归（确认没弄坏既有功能）

- SFTP / FTP 站点：列举、右键下载、拖拽上传、断点续传各一次；
- SFTP 批量传输：确认**也享受了新的文件级并发**（服务端两条路径是共用的）；
- WSL 站点：chmod / chown / 重命名 / 新建文件夹 / 删除 各一次；
- 十万文件大目录：进入不冻结（阶段 3 已顺带验）。

---

## 回给我什么

出问题时把这几样发来，定位最快：
1. `%LOCALAPPDATA%\ExplorerRemoteFs\` 下**全部 .log**（含 `rfs-tasks.log`）；
2. `wsl -d <名> -u root cat /etc/wsl.conf`（看 `[boot]`）；
3. 发行版名 + `wsl -l -q` 输出；
4. 若报解析错：那条 `LIST n=0` 的完整日志行。

---

## 已知待验风险（VM 上无法覆盖，实测可能翻车的地方）

1. **`List()` 的列数**：agent 的 ITEM 是 13 列，`WslAgentClient.List` 按 12 列
   解析（第 13 列时区偏移恒 -1，设计如此）。若实测出现条目错位/名字为空，
   就是这里。
2. **`Stat()` 对根目录的假设**：它用 `parent[..slash]` 反推父目录，根目录
   （`/xxx`）会得到 `dir = "/"`。若属性页对根目录项显示异常，先看这里。
3. **多发行版同抢 37373**：C2a 已知限制（agent 备忘里记着）。你只有一台的话
   测不到，但要知道它存在。
4. **agent 常驻会让 WSL 不再 idle 关机**（vmmem 常驻）。若你介意，
   杀掉 agent 即可（应自动降级 C1，阶段 2 的日志会变成 `probe MISS`）。
