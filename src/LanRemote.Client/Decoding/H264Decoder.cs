using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Linq;
using LanRemote.Shared;

namespace LanRemote.Client.Decoding;

/// <summary>
/// 用 ffmpeg 解码 H.264 Annex-B 码流为 BGRA 帧。
/// 关闭所有缓冲、开启 low_delay，保证解码不额外引入帧延迟。
/// </summary>
public sealed class H264Decoder : IDisposable
{
    private readonly int _width;
    private readonly int _height;
    private readonly int _outWidth;
    private readonly int _outHeight;
    private readonly Action<byte[], int> _onFrame;
    private Process? _proc;
    private Stream? _stdin;
    private Thread? _thread;
    private Thread? _monitorThread;
    private volatile bool _running;
    /// <summary>启动期就被 ffmpeg 判死的配置错误（滤镜/像素格式配不上），进程还活着但永远不出帧。</summary>
    private volatile bool _configFailed;
    /// <summary>
    /// 这条解码器已经"不可救"（滤镜链起不来 / 进程退出）。以前只有 Start 的头 1.5 秒会看这个标记，
    /// 一旦错误是在"第一帧到达"时才暴露（像素格式配不上就是这样），解码器就变成一个
    /// 吃码流但一帧不吐的僵尸：控制端表现为 收包 60/s、解码 0.0fps、在途积压、无任何 ffmpeg 报错，
    /// 而且永远不会自己恢复（2026-12-12 22:24 黑屏现场）。
    /// </summary>
    private volatile bool _broken;

    /// <summary>ffmpeg 解出来的硬件帧格式（yuv444p / nv12 …），只用于日志取证。</summary>
    public string Chroma { get; private set; } = "none";

    /// <summary>这条解码器是否还能出帧。false = 僵尸/已死，管线必须换档重建。</summary>
    public bool Healthy => _running && !_configFailed && !_broken;

    /// <summary>因为"配置失败"而失活（决定换下一档色度：同一档重试没有意义）。</summary>
    public bool ConfigFailed => _configFailed;

    /// <summary>已送进 ffmpeg 的访问单元数。</summary>
    public long Pushed => Interlocked.Read(ref _pushedFrames);

    /// <summary>ffmpeg 已经吐出来的帧数。</summary>
    public long Decoded => Interlocked.Read(ref _decodedFrames);

    /// <summary>累计 `Could not find ref with POC` 告警数（只读快照，不清零；供突发策略与统计行观测）。</summary>
    public long MissingRefCount => Interlocked.Read(ref _missingRefCount);

    /// <summary>累计 rawvideo `non monotonically increasing dts` 告警数（只读快照，不清零；仅观测，不触发重建）。</summary>
    public long DtsCount => Interlocked.Read(ref _dtsCount);

    /// <summary>待写入解码器的码流队列（收包线程只入队，写管道交给独立线程）。</summary>
    private readonly Queue<(byte[] Buffer, int Length)> _sendQueue = new();
    private readonly object _sendLock = new();
    private int _sendQueueBytes;
    private Thread? _writeThread;

    /// <summary>输入码流是 H.265 而不是 H.264（ffmpeg 需要不同的 demuxer 名）。</summary>
    public bool Hevc { get; init; }

    /// <summary>码流是真彩 4:4:4。GPU 缩放后 hwdownload 的格式必须与它一致，否则滤镜配置失败、一帧都不出。</summary>
    public bool FullChroma { get; init; }

    /// <summary>优先尝试的 hwdownload 色度（管线把"上一档失败"的教训传进来，避免每次从错档重来）。</summary>
    public string? PreferredChroma { get; init; }

    public H264Decoder(int width, int height, Action<byte[], int> onFrame)
        : this(width, height, width, height, onFrame)
    {
    }

    /// <summary>
    /// 解码并直接缩放到 outWidth×outHeight。高刷时这一步很关键：
    /// 全分辨率 BGRA 每帧 20MB，240fps 就是 4.7GB/s，CPU 根本搬不动。
    /// </summary>
    public H264Decoder(int width, int height, int outWidth, int outHeight, Action<byte[], int> onFrame)
    {
        _width = width;
        _height = height;
        _outWidth = outWidth > 0 ? outWidth : width;
        _outHeight = outHeight > 0 ? outHeight : height;
        _onFrame = onFrame;
    }

    public bool Start(string ffmpegPath)
    {
        // 先用 CUDA 硬解：4:4:4 的 HEVC 只有 NVDEC 吃得动（实测 2560×1600 硬解 127fps，软解 60fps）。
        // -hwaccel auto 会挑到 d3d11va，遇上 4:4:4 直接退回软解，帧率刚好卡在 60 下面就一路堆延迟。
        // 没有 N 卡 / 驱动老会启动即退，这时再退回 auto，别让一台机器没显卡就整条管线崩掉。
        bool needScale = _outWidth != _width || _outHeight != _height;
        string mode = Environment.GetEnvironmentVariable("LR_SCALER") ?? string.Empty;

        if (needScale && mode.Length == 0)
        {
            // 缩放在 GPU 上做（scale_cuda）：码流在 GPU 里缩到渲染尺寸，再一次性 hwdownload 回内存。
            // 实测 3440×1440→2560×1072：GPU lanczos ≈160fps、CPU fast_bilinear ≈141fps、CPU lanczos ≈90fps。
            // 省下来的这半个核就是"帧率顶到 60"和"机器发烫"之间的差额，lanczos 也比双线性锐得多。
            // NVDEC 出来的硬件帧像素格式随码流走（4:2:0 是 nv12、4:4:4 是 yuv444p），
            // hwdownload 必须点名这个格式，配不上就整个滤镜链起不来，所以按可能性依次试。
            string[] chromas = FullChroma
                ? new[] { "yuv444p", "nv12", "yuv420p" }
                : new[] { "nv12", "yuv420p", "yuv444p" };
            // 管线可以把"上一档配置失败"的教训传进来：优先试的新档排到最前面，
            // 否则每次重建都从同一个错档开始，等于原地打转。
            if (PreferredChroma is { Length: > 0 } preferred)
            {
                int at = Array.IndexOf(chromas, preferred);
                if (at > 0)
                {
                    chromas = chromas.Skip(at).Concat(chromas.Take(at)).ToArray();
                }
            }
            foreach (var chroma in chromas)
            {
                if (StartCore(ffmpegPath, "cuda", gpuScale: true, chroma)) return true;
            }
        }

        if (StartCore(ffmpegPath, "cuda", gpuScale: false, null)) return true;
        Log.Warn("CUDA 硬解不可用，改用自动选择的解码器");
        return StartCore(ffmpegPath, "auto", gpuScale: false, null);
    }

    private bool StartCore(string ffmpegPath, string hwaccel, bool gpuScale, string? hwChroma)
    {
        bool needScale = _outWidth != _width || _outHeight != _height;
        bool useGpuScale = gpuScale && needScale;
        // 4:4:4 的 HEVC/H.264 解出来仍是 bgra，只是解码器内部保留全色度，所以输出格式不用变

        // CPU 缩放滤波：GPU 路线不可用时的退路。可用环境变量 A/B：
        // LR_SCALER=bicubic / fast_bilinear / lanczos 强制走 CPU 路线。
        string cpuFlags = (Environment.GetEnvironmentVariable("LR_SCALER") is { Length: > 0 } s && s != "gpu") ? s : "bicubic";

        var sb = new System.Text.StringBuilder(512);
        sb.Append($"-hide_banner -loglevel error -nostdin -hwaccel {hwaccel} ");
        if (useGpuScale) sb.Append("-hwaccel_output_format cuda ");
        sb.Append("-probesize 65536 -analyzeduration 0 -flags low_delay ");
        // 帧级多线程会先把 N 帧扣在解码器里再开始出图（N=线程数），
        // 1080P 上就是一百多毫秒的"画面半天不来"。改成切片级并行：不攒帧、照样多核。
        // 前提是被控端编码时切了多片（-slices），两边配合才叫真低延迟。
        // LR_DECTHREAD=frame|single 仅用于真机 A/B 对照 POC/出帧时延，默认 slice。
        var decThread = Environment.GetEnvironmentVariable("LR_DECTHREAD");
        switch (decThread)
        {
            case "frame": sb.Append("-threads 4 -thread_type frame "); break;
            case "single": sb.Append("-threads 1 "); break;
            default: sb.Append("-threads 4 -thread_type slice "); break;
        }
        sb.Append($"-f {(Hevc ? "hevc" : "h264")} -i pipe:0 ");
        if (useGpuScale)
        {
            // 缩放插值算法可调，默认 bilinear。
            // 2026-12-16 现场：lanczos 在 2560×1600→1446×904、120fps 下把 GPU 缩放管线打满，
            // 解码器积压冲到 124 帧（上限 15）→ 每 3 秒跳一次关键帧 → 显示掉到 47fps。
            // 换 bilinear 后同样的负载下不再积压；要画质再用 LR_GPU_INTERP=lanczos 做 A/B。
            string interp = Environment.GetEnvironmentVariable("LR_GPU_INTERP") is { Length: > 0 } ip ? ip : "bilinear";
            sb.Append($"-vf scale_cuda={_outWidth}:{_outHeight}:interp_algo={interp},hwdownload,format={hwChroma} ");
        }
        else if (needScale) sb.Append($"-vf scale={_outWidth}:{_outHeight}:flags={cpuFlags} ");
        // 裸 H.264 管道没有时间戳，ffmpeg 会按 25fps 猜并丢帧（高刷下丢 90%），必须原样输出
        sb.Append("-fps_mode passthrough -f rawvideo -pix_fmt bgra pipe:1");

        string args = sb.ToString();
        Chroma = hwChroma ?? (useGpuScale ? "cuda" : "none");

        try
        {
            var psi = new ProcessStartInfo(ffmpegPath, args)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            _proc = Process.Start(psi);
            if (_proc == null) return false;
            _pid = _proc.Id;

            // 与被控端编码 ffmpeg 同口径：高压争抢时压最坏情况调度延迟，不改吞吐。
            // 个别受限环境不允许改子进程优先级，失败只记降级日志，不阻断出帧。
            try { _proc.PriorityClass = ProcessPriorityClass.High; }
            catch (Exception ex) { Log.Warn($"设置解码 ffmpeg 进程优先级失败（不影响解码）：{ex.Message}"); }

            _stdin = _proc.StandardInput.BaseStream;
            _proc.StandardInput.AutoFlush = true;
            _running = true;
            _configFailed = false;

            // 必须排空 stderr，否则管道写满会让 ffmpeg 阻塞。
            // 顺手把"滤镜/格式配不上"这类启动期致命错误捞出来：这种进程会活着空转、
            // 一帧都不吐，只靠 WaitForExit 判不出来（实测 GPU 缩放拿错像素格式就是这样，
            // 画面直接全黑，而且再也不会自动退到下一档）。
            _ = Task.Run(() =>
            {
                try
                {
                    while (_proc.StandardError.ReadLine() is { } line)
                    {
                        if (line.Contains("Error reinitializing filters") ||
                            line.Contains("Invalid output format") ||
                            line.Contains("Could not open encoder before EOF") ||
                            line.Contains("Error opening output files"))
                        {
                            _configFailed = true;
                        }

                        // 缺参考帧告警单独计数：供突发策略判断是否主动催 IDR（只读快照，不清零）。
                        if (line.Contains("Could not find ref"))
                        {
                            Interlocked.Increment(ref _missingRefCount);
                        }

                        // DTS 非单调告警单独计数：仅观测（裸管道无真实 pts 可对照，客户端不据此重建）。
                        if (line.Contains("non monotonically increasing dts"))
                        {
                            Interlocked.Increment(ref _dtsCount);
                        }

                        // ffmpeg 已按 -loglevel error 启动，stderr 只留错误行；进主日志便于事后核对
                        // 色度/滤镜配置失败原文（此前仅 Debug，主日志不可见，黑屏根因无法回链）。
                        Log.Info($"[解码] ffmpeg stderr：{line}");
                    }
                }
                catch
                {
                    // 忽略
                }
            });

            // 硬解/滤镜不可用时 ffmpeg 会很快退出或报配置失败：等一下再判，坏了就清干净交给下一档
            for (int waited = 0; waited < 1500; waited += 100)
            {
                if (_proc.HasExited || _configFailed) break;
                Thread.Sleep(100);
            }

            if (_proc.HasExited || _configFailed)
            {
                _running = false;
                CleanupAfterFailedStart();
                return false;
            }

            _thread = new Thread(ReadLoop)
            {
                IsBackground = true,
                Name = "h264-decode",
                Priority = ThreadPriority.AboveNormal,
            };
            _thread.Start();

            _writeThread = new Thread(WriteLoop)
            {
                IsBackground = true,
                Name = "h264-feed",
                Priority = ThreadPriority.AboveNormal,
            };
            _writeThread.Start();

            // 失活监视：Start 返回之后错误还可能到（滤镜链要等第一帧才配置），
            // 这里一直盯着，出问题立刻标 broken 并通知上层换档重建，绝不静默僵尸。
            Interlocked.Exchange(ref _startTicks, Environment.TickCount64);
            _monitorThread = new Thread(MonitorLoop)
            {
                IsBackground = true,
                Name = "h264-monitor",
                Priority = ThreadPriority.AboveNormal,
            };
            _monitorThread.Start();

            Log.Info($"[解码] 解码器已启动 chroma={Chroma} out={_outWidth}×{_outHeight} pid={SafePid()} args={args}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"启动解码器失败：{ex.Message}");
            return false;
        }
    }

    private long _startTicks;
    private int _pid;
    private bool _firstFrameLogged;

    /// <summary>启动时存下来的 pid：清理路径绝不回读 Process.Id（对象失效后会抛 InvalidOperationException）。</summary>
    private string SafePid() => _pid > 0 ? _pid.ToString() : "?";

    /// <summary>解码器失活（僵尸/退出），上层据此换档重建。</summary>
    public event Action<H264Decoder>? Broken;

    private void MonitorLoop()
    {
        while (_running)
        {
            Thread.Sleep(100);
            if (!_running) break;

            string why = string.Empty;
            if (_configFailed) why = "滤镜/像素格式配置失败（一帧不出）";
            else
            {
                bool exited;
                try { exited = _proc?.HasExited ?? true; }
                catch { exited = true; }      // 句柄已失效 → 按已退出处理
                if (exited) why = "ffmpeg 已退出";
            }

            if (why.Length == 0) continue;

            _broken = true;
            _running = false;
            Log.Error($"[解码] 解码器失活（chroma={Chroma} out={_outWidth}×{_outHeight} pid={SafePid()} 原因：{why}）→ 交给管线换档重建");
            try { Broken?.Invoke(this); } catch { /* 上层可能正在关会话 */ }
            break;
        }
    }

    private void CleanupAfterFailedStart()
    {
        try { _proc?.Kill(true); } catch { /* 已经退了 */ }
        try { _proc?.Dispose(); } catch { /* 忽略 */ }
        _proc = null;
        _stdin = null;
    }

    private void ReadLoop()
    {
        int frameSize = _outWidth * _outHeight * 4;
        var stream = _proc!.StandardOutput.BaseStream;

        while (_running)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(frameSize);
            int offset = 0;
            bool complete = false;

            try
            {
                while (offset < frameSize)
                {
                    int read = stream.Read(buffer, offset, frameSize - offset);
                    if (read <= 0) break;
                    offset += read;
                }
                complete = offset == frameSize;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                complete = false;
            }

            if (!complete)
            {
                ArrayPool<byte>.Shared.Return(buffer);
                break;
            }

            try
            {
                _onFrame(buffer, frameSize);
            }
            catch (Exception ex)
            {
                Log.Error($"渲染回调异常：{ex.Message}");
                ArrayPool<byte>.Shared.Return(buffer);
            }

            Interlocked.Increment(ref _decodedFrames);
            if (!_firstFrameLogged)
            {
                _firstFrameLogged = true;
                Log.Info($"[解码] 首帧到达 {Environment.TickCount64 - Interlocked.Read(ref _startTicks)}ms（chroma={Chroma} {_outWidth}×{_outHeight} pid={SafePid()}）");
            }
        }

        _running = false;
    }

    /// <summary>输入码流队列被整队清空时触发（pts 映射表要跟着清，否则延迟读数会永久偏差）。</summary>
    public event Action? QueueFlushed;

    /// <summary>
    /// 丢掉还没送进 ffmpeg 的码流，并把"压着多少帧"的计数归零。
    /// 用来做"跳到下一个关键帧重新起头"：管道里垫着的旧帧不清，
    /// 画面就会永远慢几百毫秒，帧率数字却照样好看。
    /// </summary>
    public void FlushInput()
    {
        lock (_sendLock)
        {
            foreach (var (buf, _) in _sendQueue) ArrayPool<byte>.Shared.Return(buf);
            _sendQueue.Clear();
            _sendQueueBytes = 0;
            Monitor.PulseAll(_sendLock);
        }

        Interlocked.Exchange(ref _pushedFrames, 0);
        Interlocked.Exchange(ref _decodedFrames, 0);
        Interlocked.Exchange(ref _missingRefCount, 0);
        Interlocked.Exchange(ref _dtsCount, 0);

        try { QueueFlushed?.Invoke(); } catch { /* 忽略 */ }
    }

    /// <summary>送入一个访问单元（一帧 H.264 数据）。</summary>
    /// <param name="ptsMs">被控端采集这一帧的时刻；0 表示没对齐时钟。</param>
    /// <param name="keyframe">关键帧不能丢（丢了后面全是花屏）。</param>
    public void Push(ReadOnlySpan<byte> data, uint ptsMs = 0, bool keyframe = false)
    {
        var queue = _sendQueue;
        if (queue == null || !_running) return;

        // 不能在这里同步写管道：收包线程一旦被 ffmpeg 的 stdin 顶住，
        // TCP 窗口就被压回去，编码端要么丢帧、要么把帧堆在它自己的缓冲里，
        // 表现出来就是"帧率一路爬坡 / 隔一阵整片卡住再慢慢恢复"。
        // 改成投进有界队列、由独立线程写：收包线程永远不被解码器拖住。
        byte[] copy = ArrayPool<byte>.Shared.Rent(data.Length);
        data.CopyTo(copy);

        lock (_sendLock)
        {
            if (_sendQueueBytes + data.Length > SendQueueLimitBytes)
            {
                // 队满说明解码器真跟不上，丢这一帧并把队列清空：
                // 让码流尽快跳到下一个关键帧重新同步，比拖着几百毫秒的陈旧画面强。
                ArrayPool<byte>.Shared.Return(copy);
                foreach (var (buf, _) in queue) ArrayPool<byte>.Shared.Return(buf);
                queue.Clear();
                _sendQueueBytes = 0;
                Interlocked.Increment(ref _droppedPackets);
                Monitor.PulseAll(_sendLock);
                // 队列一清，外面那张"第几帧对应哪个采集时刻"的表全废了，得让它一起清，
                // 否则每丢一次，画面延迟显示就永久偏差一大截（实测偏差 700ms，看着像管线坏了）。
                try { QueueFlushed?.Invoke(); } catch { /* 忽略 */ }
                return;
            }

            queue.Enqueue((copy, data.Length));
            _sendQueueBytes += data.Length;
            Interlocked.Increment(ref _pushedFrames);
            Monitor.PulseAll(_sendLock);
        }
    }

    // 1MB ≈ 0.4 秒的压缩码流（60fps 2.4MB/s）。原来给 8MB / 3MB，等于允许"解码落后 1~3 秒才反压"，
    // 反压来之前用户已经在看远古画面了。真溢出时整队清掉、等下一个 IDR 重新同步，
    // 延迟立刻回到几十毫秒——这比"拖着一秒前的画面继续放"对动鼠标的人友好得多。
    private const int SendQueueLimitBytes = 1 * 1024 * 1024;

    /// <summary>码流允许迟到多久还值得解。跟 ClientSession 的 150ms 对齐。</summary>
    private const int MaxFrameAgeMs = 150;

    /// <summary>累计因 stdin 输入队列溢出（队满整队清空）被丢掉的访问单元次数（只读快照，不清零；供主统计行观测）。
    /// 计数单位是"溢出事件次数"：一次队满会把队列里积压的多个帧一并清掉，这里只记这一次，不逐帧展开。</summary>
    public long DroppedPackets => Interlocked.Read(ref _droppedPackets);
    private long _droppedPackets;

    /// <summary>已送进 ffmpeg 的帧数 / 已吐出来的帧数。</summary>
    private long _pushedFrames;
    private long _decodedFrames;
    private long _missingRefCount;
    private long _dtsCount;

    /// <summary>
    /// 管道里还压着多少帧（送进去但没吐出来）。
    /// 这个数字是"画面延迟"唯一诚实的来源：它不为 0，画面就是慢的。
    /// </summary>
    public long InFlight => Interlocked.Read(ref _pushedFrames) - Interlocked.Read(ref _decodedFrames);

    private void WriteLoop()
    {
        var stdin = _stdin;
        var queue = _sendQueue;
        if (stdin == null || queue == null) return;

        while (_running)
        {
            byte[] buffer;
            int length;

            lock (_sendLock)
            {
                while (_running && queue.Count == 0) Monitor.Wait(_sendLock, 200);
                if (!_running) return;
                if (queue.Count == 0) continue;

                (buffer, length) = queue.Dequeue();
                _sendQueueBytes -= length;
            }

            try
            {
                stdin.Write(buffer, 0, length);
                stdin.Flush();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                _running = false;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    public void Dispose()
    {
        _running = false;

        // 叫醒等待数据的写线程，并把队列里还没送出去的码流还给池子
        lock (_sendLock)
        {
            foreach (var (buf, _) in _sendQueue) ArrayPool<byte>.Shared.Return(buf);
            _sendQueue.Clear();
            _sendQueueBytes = 0;
            Monitor.PulseAll(_sendLock);
        }

        // ⚠ 顺序不能反：**先杀进程，再关 stdin**。
        // 2026-12-16 死锁现场（dotnet-stack 实测栈）：
        //   UI 线程 ApplyVideoSize → Start → Stop → Dispose → Stream.Close → WriteFile 永久阻塞
        // 原因：ffmpeg 自己卡住不读 stdin 时，Close 里的 Flush 会往满管道里写，同步管道写没有超时，
        // 于是 Dispose 永不返回；而 Dispose 是在 `_gate` 里调的 → 收包线程卡在 Feed、整个画面归零。
        // 先 Kill 会把管道另一端砸掉，后续 Flush/Close 立刻拿到 broken pipe 并抛异常（下面已吞掉）。
        var stdin = _stdin;
        _stdin = null;              // 先摘掉引用：WriteLoop 拿到 null 就直接退出，不会再去写这条死管道
        try
        {
            if (_proc is { HasExited: false }) _proc.Kill(true);
        }
        catch
        {
            // 忽略
        }

        try { stdin?.Dispose(); } catch { /* broken pipe，正常 */ }

        // 必须等旧进程真的退出、管道真正关闭，才允许上层开新 pipe。
        // 2026-12-16 现场：旧 ffmpeg 没退干净就开了新 pipe，直接报
        // `Output file does not contain any stream` / `Error opening output file pipe:1` / `Invalid argument`，
        // 新解码器一帧不出，看门狗再重建，和被控端重建互相点火。
        try
        {
            if (_proc != null && !_proc.WaitForExit(2000))
            {
                LanRemote.Shared.Log.Warn("[解码] 旧 ffmpeg 2 秒内未退出，强制等待后再放行新 pipe");
                try { _proc.Kill(true); } catch { /* 忽略 */ }
                _proc.WaitForExit(1000);
            }
        }
        catch { /* 已退出 */ }

        try { _proc?.Dispose(); } catch { /* 忽略 */ }
        _proc = null;
        _stdin = null;
    }
}

