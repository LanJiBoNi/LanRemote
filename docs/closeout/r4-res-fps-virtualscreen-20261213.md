# R4 分辨率/帧率/虚拟屏续作：排查结论与客户端侧落地（2026-12-13）

## 闸门
- build Release `-m:1`：0 错误 0 警告。
- UnitTests：PASS=274 FAIL=0（基线 266 + 新增 8 条 PtsGuard）。

## 结论
1. **DTS 非单调**：裸管道 pts 不进 ffmpeg，内部 dts 按解码序排；并列/回退 AU 进解码器即告警。客户端新增 `PtsGuard` 入口单调保护（Shared/Video/PtsGuard.cs），VideoPipeline 配对前过滤并列/回退，清队列同步清基线；计数 `重复pts` 入诊断采样行。旧端编码器并列 pts 源头 deploy-blocked。
2. **HEVC POC 告警**：仅每会话开场到首帧 IDR 前的预热段，稳态窗口未复现；不改码。
3. **自适应 excursion**：客户端自适应只调帧率不下发分辨率；1080 波动来自旧 Agent 二进制（deploy-blocked），客户端按到达尺寸重建属正确反应。
4. **CLI 种子**：`--mode=native|client|custom --res=WxH`，仅覆盖 UI 默认，不持久化、不动协议线格式；握手后补发建屏/还原指令。
5. **矩阵 runner**：`docs/perf/matrix-res.ps1`，三模式 + 5 自定义档，口径沿用 matrix-fps.ps1。

## 改动
- `src/LanRemote.Shared/Video/PtsGuard.cs`（新增）
- `src/LanRemote.Client/VideoPipeline.cs`（基线/计数/保护/清零）
- `src/LanRemote.Client/MainWindow.cs`（种子、补发指令、采样行）
- `src/LanRemote.Client/Program.cs`（种子解析）
- `tools/UnitTests/Program.cs`（8 用例）
- `docs/perf/matrix-res.ps1`（新增）

## 挂起
旧端帧率钳制/并列 pts 源头、1080 excursion 根因均待新 Agent bundle 部署后真机复核；其余历史挂起项不变。
