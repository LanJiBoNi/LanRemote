# LanRemote（旧版 · 归档）

Windows 局域网远控：主控端（`LanRemote.Host`，产物 `LanRemote.exe`）+ 被控端（`LanRemote.Agent`，Windows 服务）+ 共享层（`LanRemote.Shared`）+ 客户端库（`LanRemote.Client`，WPF）。

## 仓库关系

| 远程 | 地址 | 角色 |
|---|---|---|
| `origin` | https://gitee.com/feidaofubuq/LanRemote | **原主仓库**（历史上所有开发都在这里） |
| `github` | https://github.com/LanJiBoNi/LanRemote | **镜像 / 归档**（内容与 Gitee 一致，只做备份与外部可读） |

推送约定：先推 `origin`（Gitee），再推 `github`（GitHub）；两边分支一一对应。

## 当前状态

- 工作分支：`feat/p0abc-p1de-heal-20261212`（已推进到 `chore(cleanup)` 提交）
- 其他分支：`main`、`feat/p2-closeout`、`feat/perf-trace-v1`、`feat/vdd-merge-20261212`
- 单文件客户端：`dist\ClientRun-20261223-2023\LanRemote.exe`（197,517,263 字节，含全屏任务栏自动隐藏）
- **本仓库已冻结**：不再新增功能与设计文档。新架构从零重写在 `LanRemote-Next` 仓库进行，本仓库只作"已知坑清单"与可回退版本。

## 已知未修项（接手前必读）

| 项 | 现象 / 现状 | 入口 |
|---|---|---|
| **T20 切换显示器并恢复** | TestSuite 用例 `T20 切换显示器并恢复`：真机多屏切换后恢复不可靠，属未修项 | `tools\TestSuite\Program.cs`（`Run("T20 切换显示器并恢复"`） |
| **息屏钉死（D6 物理屏熄不掉）** | 物理屏 0.6 秒被 Windows 挂回，连摘 4 次失败；待用 CCD 拓扑替换 `ApplyMode`。附带的"息屏即掉线"已定性为客户端看门狗误杀（`VideoStallTick` 只看有没有新帧）+ 显示器断电后 DXGI `ACCESS_LOST`，靠 `forceGdi` 走 BitBlt 兜底 | `src\LanRemote.Agent\SystemTools\DisplayTopology.cs`、`VirtualScreen.cs`、`PowerControl.cs`；`src\LanRemote.Client\MainWindow.cs` |
| **ArchTests 债** | 原 `tools\ArchTests` 的大文件行数棘轮（`CheckLineBudget`，只许降不许涨）基线已随 v2 重写作废，该目录已整体删除（未入库，无历史可回溯）；架构约束改为在 `LanRemote-Next` 重新定义 | — |

## 本轮清理（可回溯）

`docs\review`、`docs\perf`（含 3.77 GB 原始帧转储）、根 `README.md`（旧 61 KB 工程约定）、`tools\ArchTests` 已删除，删除前全部打包到仓库外：
`C:\Users\Lan\DouBao\chats\2026-12-21\new-chat-2\LanRemote-v2\backup\*.zip`（条目数已逐个校验）。

`docs\architecture`、`docs\closeout`、`docs\_vid`、`docs\reverse` 保留。

## 已实测的硬事实（新架构的预算来源）

- 客户端全屏渲染面 3434×1438 时解码只剩 **70 fps**（`[显示]` 中位 69.4 / 最大 81.6）；小窗 1422 宽可到 121 fps → 瓶颈在 WPF 上屏 + 解码后 CPU 回读。
- 4K 受 60 Hz 面板 vsync 限制最大 **55.5 fps**；被控端 4K 因每帧 11.9 MB 走裸流管道（760 MB/s 上限）被压到 **61 fps**。
- 2560×1600 走 ddagrab GPU 直通可满 **120 fps**。
- 延迟中位 **266~328 ms**、P95 **609~734 ms**，根因是接收端队列堆积 35~47 帧 + 视频走 TCP。
- SYSTEM worker 点 UAC 成功样本：`verdict=已被系统接受 … 点中=consent(管理员) … 被控端权限=管理员`。
