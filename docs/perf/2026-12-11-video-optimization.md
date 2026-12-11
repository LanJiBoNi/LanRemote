# 视频链路优化记录（2026-12-11）

测试装置：同一台机器回环，Agent `--no-elevate --no-discovery --token DEMO-2026 --fps 60 --capture dxgi`，
Client `127.0.0.1 8765`，片源 `motion-3440x1440-60.mp4` 全屏循环，客户端窗口置顶挪到副屏。
脚本：`docs\perf\run-bench.ps1 -TrueColor <bool> -Seconds <n> -Tag <名> -MaxRender <像素>`。

## 一、这轮改了什么

### 1. 位图格式：Bgra32 → Pbgra32（写图 16ms → 0ms）
WPF 的合成面是 Pbgra32。声明成 Bgra32 时每帧 `WritePixels` 都要在 UI 线程做一次逐像素"直通→预乘"转换，
3440×1440 实测 **16 ms/帧**，正好吃光 60Hz 一帧的预算。帧 alpha 恒 255，两种格式字节完全等价，改成 Pbgra32 后 **0 ms**。

### 2. 修掉每帧 11MB 的大对象泄漏（本轮最大收益）
`RenderPending()` 把帧画进位图后**从来没有把缓冲还给 ArrayPool**，等于每帧丢一个 2560×1072×4 ≈ 10.5MB 的 LOH 对象，
每秒往堆里灌 600MB 垃圾。统计里可以清楚看到：GC2 **每 5 秒 100 次**、GC 暂停 325ms/30s。
在 `finally` 里归还后：**GC2 全程 3 次、暂停 30ms**，客户端 CPU 从 **46~72% 核降到 20~26% 核**。
这条同时解释了"机器发烫"和"时不时整片卡一下"。

### 3. 缩放下放到 GPU（scale_cuda + lanczos）
原来解码出来在 CPU 上用 swscale 缩到渲染尺寸。现改为
`-hwaccel cuda -hwaccel_output_format cuda -vf scale_cuda=W:H:interp_algo=lanczos,hwdownload,format=<nv12|yuv444p>`。

CLI 实测（3440×1440 4:4:4 → 2560×1072，360 帧）：

| 路径 | 吞吐 | 画质 |
| --- | --- | --- |
| CPU fast_bilinear | ≈141 fps | 文字糊、细线闪 |
| CPU bicubic | ≈95 fps | 尚可 |
| CPU lanczos | ≈90 fps | 好，但吃 CPU |
| **GPU scale_cuda lanczos** | **≈160 fps** | 好 |

也就是说这轮是"更清楚 + 更省 CPU"同时拿到。**注意**：`hwdownload` 的格式必须与 NVDEC 出来的硬件帧一致
（4:2:0 → `nv12`，4:4:4 → `yuv444p`），配不上会报 `Invalid output format`，滤镜链起不来、进程活着但一帧不出。

### 4. 解码器启动校验：宁可退档，不许黑屏
`StartCore` 原来只 `WaitForExit(600)`。上面那种"配置失败但进程不退"的情况会被当成启动成功，
结果就是**永久黑屏且不再自动降级**。现在：①按可能性依次尝试 `yuv444p / nv12 / yuv420p`；
②监听 stderr 里的 `Error reinitializing filters` / `Invalid output format` / `Could not open encoder before EOF`，
命中即判失败；③最多等 1.5s 再做判定。

### 5. 收包与喂帧解耦
`H264Decoder.Push` 原来在**收包线程上同步写 ffmpeg 的 stdin 并 Flush**。解码器一慢，收包线程被顶住，
TCP 窗口压回去，编码端只能把帧堆在自己缓冲区里。现改为有界队列（8MB）+ 独立写线程，
队满则清空队列跳到下一个关键帧重新同步。

### 6. 渲染调度两处修正
- 帧到达时补一次渲染（`_renderScheduled` 去重），消掉"帧刚好在刷新节拍之后到达要干等一整帧"的 15ms 排队；
- **优先级必须是 `DispatcherPriority.Input`，不能用 `Render`**——`Render` 是 MediaContext 自己的合成优先级，
  在它上面持续投递会把 WPF 合成线程挤死（实测节拍 197/s → 12/s，解码一起趴窝）。

### 7. 探针与统计
- 日志新增「收包 N 个」「GC2 次数 / 累计暂停毫秒」「节拍 N/s」，用于区分"帧没到"和"本机画不动"；
- 基准脚本挪窗口时加 `SWP_TOPMOST`：窗口被遮挡后 WPF 会停止合成，之前多次测出的"节拍 12/s"就是这个假象。

## 二、结果（真彩 4:4:4，2560 渲染，40~60 秒长跑）

| 指标 | 改前 | 改后 |
| --- | --- | --- |
| 写图耗时 | 16 ms/帧 | 0 ms |
| 客户端 CPU | 46~72% 核 | **20~26% 核** |
| GC2（5 秒内） | ≈100 次 | **0~1 次** |
| 稳态解码/显示 | 40~50 fps | **56~59 fps / 58~59 fps** |
| 画面延迟 | 47~125 ms 且持续爬升 | 15~47 ms |

## 三、还没解决的（下一步，别重复踩）

**现象**：编码端心跳稳定 182 包/3s（≈60fps），客户端"收包"却只有 **26→52 个/秒，并且一路爬坡**，
解码数几乎等于收包数。也就是说 **帧根本没到客户端**，不是解码不出来、不是画不动（CPU 20%、GC 3 次、写图 0ms 都证伪了）。

已经排除的：编码端出帧能力（60/s 稳定）、解码吞吐（CLI 160fps）、CPU 缩放、GC、WPF 位图通道、喂帧阻塞（已解耦）、窗口遮挡。

下一步该埋的计数器（都还没有）：
1. 被控端：**真正写进 socket 的字节数与包数**（区别于 `TryWrite` 入队成功数）——判断是不是发送侧在攒队；
2. 被控端：编码器输出队列深度 / `FramedConnection` 内部待发队列长度——攒队会直接表现为这里暴涨；
3. 客户端：单条消息的收包耗时分布（P50/P99）——排查收包线程本身是否有 per-message 抖动。

已知另外两个待办：
- 自适应降档是 60→30 的断崖（`FpsLadder` 中间没有 45/50），用户"设 60 只得到 30"就是它；
- `MaxRenderWidth = 2560` 把 3440 宽的主屏缩到 2560 再放大回窗口，二次重采样本身就是"看起来不够无损"的来源，
  长期正解是**让被控端直接按控制端窗口像素编码**，解码端零缩放。