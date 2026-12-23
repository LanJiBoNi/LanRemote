using System.Diagnostics;
using System.IO;
using LanRemote.Client;
using LanRemote.Shared;

// 无头验收器：直接复用控制端的 ClientSession，对被控端做分辨率门控 / 关闭屏幕 / 分辨率×帧率回归。
// 用法：
//   CloseoutCheck ready  <host> <port> <token>                       仅握手并打印被控端信息
//   CloseoutCheck update <host> <port> <token>                       发 InstallUpdate 让被控端自更新，然后等它回来
//   CloseoutCheck smoke  <host> <port> <token> <恢复判据fps>          跑完整回归序列

string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "ready";
string host = args.Length > 1 ? args[1] : "192.168.31.8";
int port = args.Length > 2 ? int.Parse(args[2]) : 8765;
string token = args.Length > 3 ? args[3] : "LAN2026";
int recoverFps = args.Length > 4 && int.TryParse(args[4], out int rf) ? rf : 50;

var clock = Stopwatch.StartNew();
long Ms() => clock.ElapsedMilliseconds;
void Say(string text) => Console.WriteLine($"[{Ms(),6}ms] {text}");

var stats = new List<Sample>();
var statGate = new object();
int disconnectCount = 0;
HelloAckMessage? ack = null;

var session = new ClientSession();
session.HandshakeCompleted += a =>
{
    ack = a;
    Say($"HelloAck: status={a.Status} app={a.AppVersion} codec={a.Codec} fps={a.Fps} 加密={a.Encrypted} 缩放={a.ScalePercent}%");
    for (int i = 0; i < a.Monitors.Count; i++)
    {
        var m = a.Monitors[i];
        Say($"  显示器[{i}]{(i == a.ActiveMonitor ? "*" : " ")} {m.Width}x{m.Height} @({m.X},{m.Y}) primary={m.Primary} {m.Name}");
    }
};
session.StatsUpdated += s =>
{
    int at;
    lock (statGate)
    {
        at = (int)Ms();
        stats.Add(new Sample(at, s.Fps, s.BitrateKbps, s.QueuedFrames, s.CaptureUs, s.EncodeUs));
    }
    Say($"stats fps={s.Fps,3} kbps={s.BitrateKbps,6} queue={s.QueuedFrames} cap={s.CaptureUs}us enc={s.EncodeUs}us");
};
session.Disconnected += why =>
{
    disconnectCount++;
    Say($"**断链** {why}");
};
session.DisplayInfoReceived += d =>
{
    Say($"DisplayInfo: active={d.ActiveMonitor} 屏数={d.Monitors.Count} " +
        string.Join(" | ", d.Monitors.Select(m => $"{m.Width}x{m.Height}")));
};
session.ControlAckReceived += a => Say($"ControlAck: action={a.Action} ok={a.Ok} {a.Detail}");

bool Connect()
{
    if (!session.Connect(host, port, token, monitorIndex: 0, maxFps: 60, clipboardSync: false, requestEncryption: true))
    {
        Say("连接失败");
        return false;
    }
    return true;
}

List<Sample> Snapshot()
{
    lock (statGate) return stats.ToList();
}

void ClearStats()
{
    lock (statGate) stats.Clear();
}

// 采样一段窗口，并算出「从命令发出到 fps 连续两拍达到判据」的恢复耗时
SwitchResult RunStep(string name, Action send, int windowSec, bool expectReconnect)
{
    var result = new SwitchResult { Name = name };
    ClearStats();
    int discBefore = disconnectCount;
    long tCmd = Ms();
    send();
    result.CommandAtMs = (int)tCmd;
    long tRecover = -1;
    int hit = 0;
    var window = TimeSpan.FromSeconds(windowSec);
    var end = Ms() + windowSec * 1000;
    var lastCount = 0;
    while (Ms() < end)
    {
        Thread.Sleep(250);
        List<Sample> view;
        lock (statGate) view = stats.ToList();
        for (int i = lastCount; i < view.Count; i++)
        {
            if (view[i].Fps >= recoverFps)
            {
                if (++hit >= 2 && tRecover < 0) tRecover = view[i].AtMs - (int)tCmd;
            }
            else
            {
                hit = 0;
            }
            if (i == 0) result.FirstFps = view[i].Fps;
        }
        lastCount = view.Count;
    }
    lock (statGate)
    {
        result.Samples = stats.ToList();
    }
    result.RecoverMs = (int)tRecover;
    result.Disconnects = disconnectCount - discBefore;
    if (result.Samples.Count > 0)
    {
        result.MinFps = result.Samples.Min(s => s.Fps);
        result.AvgFps = (int)Math.Round(result.Samples.Average(s => s.Fps));
    }
    Console.WriteLine();
    Say($"【{name}】命令后 {result.Samples.Count} 拍：首拍 fps={(result.Samples.Count > 0 ? result.Samples[0].Fps : -1)} " +
        $"最低={result.MinFps} 均值={result.AvgFps} 恢复耗时={(result.RecoverMs < 0 ? "未恢复" : result.RecoverMs + "ms")} 断链={result.Disconnects} " +
        $"fps序列=[{string.Join(",", result.Samples.Select(s => s.Fps))}]");
    Console.WriteLine();
    Console.Out.Flush();
    return result;
}

if (mode == "dump")
{
    // 手工握手 + 逐条打印收到的报文类型与长度，用来查"老被控端 + 新控制端"的报文兼容性
    using var tcp = new System.Net.Sockets.TcpClient { NoDelay = true, ReceiveBufferSize = 1 << 20 };
    tcp.Connect(host, port);
    var stream = tcp.GetStream();
    byte[] key;
    HelloAckMessage ack0;
    using (var raw = new FramedConnection(stream, null, leaveOpen: true))
    {
        var buffer = new MessageBuffer();
        if (!raw.TryRead(buffer) || buffer.Type != MessageType.Challenge) { Say("未收到 Challenge"); return 1; }
        var ch = ChallengeMessage.Parse(buffer.Span);
        key = Auth.DeriveKey(token, ch.Salt);
        var hello = new HelloMessage
        {
            Version = ProtocolInfo.Version,
            MonitorIndex = 0,
            PreferredCodec = VideoCodec.H264,
            MaxFps = 60,
            Flags = 1,
            Response = Auth.ComputeResponse(key, ch.Nonce),
        };
        raw.TryWrite(MessageType.Hello, hello.Serialize());
        if (!raw.TryRead(buffer) || buffer.Type != MessageType.HelloAck) { Say("未收到 HelloAck"); return 1; }
        ack0 = HelloAckMessage.Parse(buffer.Span);
        Say($"HelloAck app={ack0.AppVersion} codec={ack0.Codec} 加密={ack0.Encrypted}");
    }

    using var conn = new FramedConnection(stream, ack0.Encrypted ? key : null);
    var msg = new MessageBuffer();
    var end = Ms() + 12000;
    while (Ms() < end)
    {
        if (!conn.TryRead(msg)) { Say("读中断"); break; }
        string extra = string.Empty;
        if (msg.Type == MessageType.ControlAck)
        {
            var hex = Convert.ToHexString(msg.Span[..Math.Min(msg.Span.Length, 40)]);
            try
            {
                var a = ControlAckMessage.Parse(msg.Span);
                extra = $"解析成功 action={a.Action} ok={a.Ok} detail=\"{a.Detail}\"";
            }
            catch (Exception ex)
            {
                extra = $"解析失败：{ex.GetType().Name} {ex.Message}";
            }
            Say($"收到 ControlAck len={msg.Length} hex={hex} → {extra}");
        }
        else if (msg.Type != MessageType.Video)
        {
            Say($"收到 {msg.Type} len={msg.Length}");
        }
    }
    return 0;
}

if (mode == "cell")
{
    // ── 单格矩阵采集（测试工装；产品代码零改动）──
    // 用法：cell <host> <port> <token> <fps> <resW> <resH> <nativeW> <nativeH> [steadySec] [baseSec]
    // 流程：连上（Hello.MaxFps=fps）→ 发原生档做 baseline → 发目标档 → 两个记录各按窗口采样 →
    //       体面断开。全程不注入任何键鼠事件。
    int fpsTier = args.Length > 4 ? int.Parse(args[4]) : 60;
    int resW = args.Length > 5 ? int.Parse(args[5]) : 0;
    int resH = args.Length > 6 ? int.Parse(args[6]) : 0;
    int steadySec = args.Length > 9 ? int.Parse(args[9]) : 20;
    int baseSec = args.Length > 10 ? int.Parse(args[10]) : 8;

    string ffmpeg = FfmpegLocator.Locate(null) ?? string.Empty;
    var surf = new CellSurface();
    var pl = new VideoPipeline(surf, ffmpeg);
    pl.NeedKeyframe = () => session.RequestKeyframe();
    long pktCount = 0, pktTicks = 0;
    StatsMessage? lastStats = null;

    bool ok = session.Connect(host, port, token, monitorIndex: 0, maxFps: fpsTier, clipboardSync: false, requestEncryption: true);
    if (!ok) { Say("连接失败"); return 1; }
    session.VideoHandler = p =>
    {
        Interlocked.Increment(ref pktCount);
        Interlocked.Exchange(ref pktTicks, Environment.TickCount64);
        pl.Feed(p);
    };
    session.StatsUpdated += s => lastStats = s;
    session.DisplayInfoReceived += d =>
    {
        if (d.Monitors.Count == 0) return;
        var m = d.Monitors[Math.Clamp(d.ActiveMonitor, 0, d.Monitors.Count - 1)];
        if (m.Width > 0) pl.Start(m.Width, m.Height, ack!.Codec, m.Width, m.Height, false);
    };

    int nW = args.Length > 7 ? int.Parse(args[7]) : (ack!.Monitors[ack.ActiveMonitor].Width);
    int nH = args.Length > 8 ? int.Parse(args[8]) : (ack!.Monitors[ack.ActiveMonitor].Height);
    pl.Start(nW, nH, ack!.Codec, nW, nH, false);
    Say($"cell fps档={fpsTier} 目标={resW}x{resH} 原生={nW}x{nH} codec={ack.Codec} ffmpeg={(ffmpeg.Length > 0 ? "有" : "缺")}");

    // CPU 口子：本进程 + 本次会话起出来的 ffmpeg 子进程，都按"单核百分比"算
    // 用 pid→CPU 快照做差：中途退出的 ffmpeg 不会被算成"负占用"
    HashSet<int> PfxPids() => Process.GetProcessesByName("ffmpeg").Select(p => { int id = p.Id; p.Dispose(); return id; }).ToHashSet();
    Dictionary<int, double> CpuSnapshot(HashSet<int> pids)
    {
        var d = new Dictionary<int, double>();
        using (var self = Process.GetCurrentProcess()) d[self.Id] = self.TotalProcessorTime.TotalMilliseconds;
        foreach (int id in pids)
        {
            double v = 0;
            try { using var p = Process.GetProcessById(id); v = p.TotalProcessorTime.TotalMilliseconds; }
            catch { }
            d[id] = v;
        }
        return d;
    }
    double CpuDelta(Dictionary<int, double> snap)
    {
        double total = 0;
        foreach (var kv in snap)
        {
            double now = kv.Value;
            try { using var p = Process.GetProcessById(kv.Key); now = p.TotalProcessorTime.TotalMilliseconds; }
            catch { now = kv.Value; }   // 已退出：按基线算，增量 0
            total += Math.Max(0, now - kv.Value);
        }
        return total;
    }

    CellRec Measure(string name, Action? send, int seconds)
    {
        session.TakeDroppedOldest(); session.TakeDroppedResync();
        pl.TakeDroppedLate();
        long f0 = Interlocked.Read(ref surf.Frames);
        int disc0 = disconnectCount;
        long cmdTick = Environment.TickCount64;
        surf.CmdTick = cmdTick;
        surf.FirstNewTicks = 0;
        send?.Invoke();

        // 首帧耗时：命令发出 → 第一帧"新画面"解码出图（用帧的 pts ≥ 命令时刻判，避免把旧尺寸的帧算进来）
        long firstMs = -1;
        long deadline = Ms() + 30000;
        while (Ms() < deadline)
        {
            long fn = Interlocked.Read(ref surf.FirstNewTicks);
            if (fn != 0) { firstMs = fn - cmdTick; break; }
            if (send == null && Interlocked.Read(ref surf.Frames) > f0) { firstMs = 0; break; }
            Thread.Sleep(5);
        }
        // 稳态窗口从"首帧出图"起算：切档那 1~3 秒是空窗，算进去会把稳态帧率稀释掉
        long tFirst = Ms();
        var pids = PfxPids();
        var cpuSnap = CpuSnapshot(pids);
        long pBase = Interlocked.Read(ref pktCount), fBase = Interlocked.Read(ref surf.Frames);
        session.TakeDroppedOldest(); session.TakeDroppedResync(); pl.TakeDroppedLate();

        // 逐秒序列：看得出"一直慢"还是"先慢后恢复"
        var series = new List<double[]>();
        long pPrev = pBase, fPrev = fBase, tPrev = tFirst;
        while (Ms() < tFirst + seconds * 1000L)
        {
            Thread.Sleep(1000);
            long pn = Interlocked.Read(ref pktCount), fn = Interlocked.Read(ref surf.Frames);
            long tn = Ms();
            double dt = Math.Max(1, tn - tPrev) / 1000.0;
            series.Add(new double[] { (fn - fPrev) / dt, (pn - pPrev) / dt });
            pPrev = pn; fPrev = fn; tPrev = tn;
        }
        long p1 = Interlocked.Read(ref pktCount), f1 = Interlocked.Read(ref surf.Frames);
        double cpu1 = CpuDelta(cpuSnap);
        long elapsed = Math.Max(1, Ms() - tFirst);

        // 稳态 = 后一半的均值（前一半留给解码器/编码器爬坡）
        int skip = series.Count / 2;
        var tail = series.Skip(skip).ToList();
        double steadyDec = tail.Count > 0 ? tail.Average(s => s[0]) : 0;
        double steadyPkt = tail.Count > 0 ? tail.Average(s => s[1]) : 0;

        var r = new CellRec
        {
            Name = name,
            FirstFrameMs = (int)firstMs,
            PktPerSec = steadyPkt,
            DecFps = steadyDec,
            PktAvg = (p1 - pBase) * 1000.0 / elapsed,
            DecAvg = (f1 - fBase) * 1000.0 / elapsed,
            DropOldest = session.TakeDroppedOldest(),
            DropResync = session.TakeDroppedResync(),
            DropLate = pl.TakeDroppedLate(),
            Disconnects = disconnectCount - disc0,
            AgentFps = lastStats?.Fps ?? -1,
            AgentQueue = lastStats?.QueuedFrames ?? -1,
            AgentKbps = lastStats?.BitrateKbps ?? -1,
            WindowMs = (int)elapsed,
            CpuPct = Math.Round(Math.Max(0, cpu1) / elapsed * 100.0, 1),
            Series = string.Join(",", series.Select(s => $"{(int)Math.Round(s[0])}/{(int)Math.Round(s[1])}")),
        };
        var s3 = pl.PerfS3.TakeWindow();
        var s4 = pl.PerfS4.TakeWindow();
        r.S3Ms = s3.TextMs;
        r.S4Ms = s4.TextMs;
        r.SizeW = surf.SizeW; r.SizeH = surf.SizeH;
        Console.WriteLine($"CELL|at={DateTime.Now:HH:mm:ss}|" + r.ToLine(fpsTier, resW == 0 ? nW : resW, resH == 0 ? nH : resH));
        Console.Out.Flush();
        return r;
    }

    Measure("base", () => session.SendDisplayMode(nW, nH), baseSec);
    if (resW > 0 && resH > 0 && (resW != nW || resH != nH))
    {
        session.SendQuality(fpsTier, 0);
        Measure("target", () => session.SendDisplayMode(resW, resH), steadySec);
    }
    else
    {
        session.SendQuality(fpsTier, 0);
        Measure("target", null, steadySec);
    }

    // 体面收尾：先把桌面交回原生，再断开会话（不发任何键鼠）
    if (resW > 0 && resH > 0 && (resW != nW || resH != nH))
    {
        session.SendDisplayMode(nW, nH);
        Thread.Sleep(3000);
    }
    pl.Dispose();
    session.Dispose();
    Say("cell 结束（体面断开，未注入任何输入）");
    return 0;
}

if (!Connect()) return 1;

var writePath = Path.Combine(AppContext.BaseDirectory, "closeout-result.txt");
var lines = new List<string>();
void Flush()
{
    File.WriteAllLines(writePath, lines);
}
lines.Add($"mode={mode} host={host}:{port} at={DateTime.Now:yyyy-MM-dd HH:mm:ss}");
Flush();

if (mode == "idr")
{
    // 用法：CloseoutCheck idr <host> <port> <token> [seconds=30] [everyMs=1000]
    // 回归：控制端每 1s 请求一次关键帧，持续 N 秒，会话不许死。
    // 2026-12-12 22:09:07 现场：连催关键帧触发被控端 RequestKeyframe 就地重启管道，
    // CleanupProcess 读到已失效的 Process.Id 抛 InvalidOperationException，会话直接死，
    // 客户端只剩 5 包/s、解码 0.2fps。这里按秒记录收包数，全程不出异常、会话不断。
    int seconds = args.Length > 4 ? int.Parse(args[4]) : 30;
    int everyMs = args.Length > 5 ? int.Parse(args[5]) : 1000;
    const int targetFps = 60;

    long lastPkt = 0;
    int pktCount = 0;
    session.VideoHandler = p =>
    {
        Interlocked.Increment(ref pktCount);
        Interlocked.Exchange(ref lastPkt, Ms());
    };

    bool disconnected = false;
    session.Disconnected += _ => disconnected = true;

    session.SendQuality(targetFps, 0);
    Say($"idr 回归：先以 {targetFps}fps 稳态 5s，之后每 {everyMs}ms 请求一次关键帧，共 {seconds}s");
    Thread.Sleep(5000);

    int bad = 0;
    int maxRecv = 0, minRecv = int.MaxValue;
    for (int sec = 1; sec <= seconds; sec++)
    {
        int before = Volatile.Read(ref pktCount);
        long t0 = Ms();
        int reqs = 0;
        while (Ms() - t0 < 1000)
        {
            session.RequestKeyframe();
            reqs++;
            Thread.Sleep(everyMs);
        }

        int recv = Volatile.Read(ref pktCount) - before;
        bool fpsOk = Math.Abs(recv - targetFps) <= targetFps * 0.10;
        if (!fpsOk) bad++;
        if (recv > maxRecv) maxRecv = recv;
        if (recv < minRecv) minRecv = recv;
        string txt = $"IDR|sec={sec}|recv={recv}|target={targetFps}|fpsOk={fpsOk}|reqs={reqs}"
                     + $"|alive={!disconnected}|lastFrameAge={Ms() - Volatile.Read(ref lastPkt)}ms"
                     + $"|at={DateTime.Now:HH:mm:ss}";
        lines.Add(txt);
        Say(txt);
        Flush();
        if (disconnected) break;
    }

    lines.Add($"IDR-SUMMARY|seconds={seconds}|minRecv={(minRecv == int.MaxValue ? 0 : minRecv)}|maxRecv={maxRecv}"
              + $"|bad={bad}|disconnected={disconnected}|verdict={(disconnected ? "会话被打死" : bad == 0 ? "通过" : "帧率不达标")}");
    Say($"idr 回归结束：最低 {minRecv}/s、最高 {maxRecv}/s、不达标秒数 {bad}、会话{(disconnected ? "已断开" : "存活")}");
    Flush();
    session.Dispose();
    return disconnected ? 2 : 0;
}

if (mode == "idrdec")
{
    // 用法：CloseoutCheck idrdec <host> <port> <token> [seconds=12] [everyMs=1000] [fps=60] [outW=1446] [outH=904] [reqW=0] [reqH=0]
    //
    // 黑屏黑箱的端到端验收：只认控制端解码侧的证据。
    //  1) 新会话 3 秒内出首帧（0.0fps 变正数）
    //  2) 之后每 everyMs 请求一次关键帧，每秒的"解码 fps"必须落在 目标 ±10%
    //  3) 本次会话起出来的 ffmpeg 解码器个数必须恒 = 1
    // 以前只量"收包 fps"是量不出黑屏的：收包 60/s、解码 0.0fps 的会话在收包口径下完全达标。
    int seconds = args.Length > 4 ? int.Parse(args[4]) : 12;
    int everyMs = args.Length > 5 ? int.Parse(args[5]) : 1000;
    int targetFps = args.Length > 6 ? int.Parse(args[6]) : 60;
    // 渲染尺寸要跟真实窗口一致（1446×904 那条 GPU 缩放路径），否则 4K 原尺寸下载会把
    // 解码吞吐压到个位数帧，量出来的不是"黑屏修没修好"，而是"PCIe 带宽不够"。
    int outW = args.Length > 7 ? int.Parse(args[7]) : 1446;
    int outH = args.Length > 8 ? int.Parse(args[8]) : 904;
    int reqW = args.Length > 9 ? int.Parse(args[9]) : 0;
    int reqH = args.Length > 10 ? int.Parse(args[10]) : 0;

    string ffmpeg = FfmpegLocator.Locate(null) ?? string.Empty;
    var surf = new CellSurface();
    var pl = new VideoPipeline(surf, ffmpeg);
    pl.NeedKeyframe = () => session.RequestKeyframe();

    long pktCount = 0;
    long firstFrameTick = 0;
    bool disconnected = false;
    session.Disconnected += _ => disconnected = true;

    bool okc = session.Connect(host, port, token, monitorIndex: 0, maxFps: targetFps, clipboardSync: false, requestEncryption: true);
    if (!okc) { Say("连接失败"); return 1; }

    session.VideoHandler = p =>
    {
        Interlocked.Increment(ref pktCount);
        Interlocked.CompareExchange(ref firstFrameTick, Environment.TickCount64, 0);
        pl.Feed(p);
    };
    session.DisplayInfoReceived += d =>
    {
        if (d.Monitors.Count == 0) return;
        var m = d.Monitors[Math.Clamp(d.ActiveMonitor, 0, d.Monitors.Count - 1)];
        if (m.Width > 0) pl.Start(m.Width, m.Height, ack!.Codec, outW, outH, false);
    };
    int nW = ack!.Monitors[ack.ActiveMonitor].Width;
    int nH = ack.Monitors[ack.ActiveMonitor].Height;
    if (reqW > 0 && reqH > 0) { session.SendOutputSize(reqW, reqH); Thread.Sleep(300); }
    session.SendQuality(targetFps, 0);
    pl.Start(nW, nH, ack.Codec, outW, outH, false);
    long startTick = Environment.TickCount64;
    Say($"idrdec：目标 {targetFps}fps，原生 {nW}x{nH}，渲染 {outW}x{outH}，codec={ack.Codec}，ffmpeg={(ffmpeg.Length > 0 ? "有" : "缺")}");

    // 只数"本次会话起出来的" ffmpeg：机器上可能还有别人（另一条控制端）的解码器，
    // 按名字数总数会把它们算进来，那样"ffmpeg 恒=1"就永远不过。
    DateTime runStart = DateTime.Now;
    int OwnFfmpeg()
    {
        int n = 0;
        foreach (var p in Process.GetProcessesByName("ffmpeg"))
        {
            try { if (p.StartTime >= runStart.AddSeconds(-2)) n++; }
            catch { /* 进程刚退，拿不到启动时间 */ }
            finally { p.Dispose(); }
        }
        return n;
    }

    // 首帧：只认管线自己的口径（解码器建起→第一帧出图），不再用"启动时刻"近似
    int firstFrameMs = -1;
    while (Environment.TickCount64 - startTick < 6000)
    {
        int v = pl.FirstFrameLatencyMs;
        if (v >= 0) { firstFrameMs = v; break; }
        Thread.Sleep(20);
    }
    Say($"idrdec：首帧 {firstFrameMs}ms（判据 ≤3000ms）");

    // 给编码器/解码器 3 秒爬坡，之后才按秒催关键帧；基线取"不催关键帧"的 1 秒真实解码帧数
    Thread.Sleep(3000);
    disconnected = false;
    long fSettle = Interlocked.Read(ref surf.Frames);
    Thread.Sleep(1000);
    Say($"idrdec：爬坡后不催关键帧的 1 秒解码 {(int)(Interlocked.Read(ref surf.Frames) - fSettle)} 帧（基线）");

    int bad = 0;
    int minDec = int.MaxValue, maxDec = 0;
    int maxFf = 0;
    for (int sec = 1; sec <= seconds; sec++)
    {
        long f0 = Interlocked.Read(ref surf.Frames);
        int p0 = (int)Interlocked.Read(ref pktCount);
        long t0 = Ms();
        int reqs = 0;
        while (Ms() - t0 < 1000)
        {
            session.RequestKeyframe();
            reqs++;
            Thread.Sleep(everyMs);
        }

        int dec = (int)(Interlocked.Read(ref surf.Frames) - f0);
        int recv = (int)Interlocked.Read(ref pktCount) - p0;
        int ff = OwnFfmpeg();
        bool decOk = dec > 0 && Math.Abs(dec - targetFps) <= targetFps * 0.10;
        bool ffOk = ff == 1;
        if (!decOk || !ffOk) bad++;
        if (dec > maxDec) maxDec = dec;
        if (dec < minDec) minDec = dec;
        if (ff > maxFf) maxFf = ff;

        string txt = $"IDRDEC|sec={sec}|dec={dec}|recv={recv}|target={targetFps}|decOk={decOk}|ffmpeg={ff}|ffOk={ffOk}"
                     + $"|reqs={reqs}|alive={!disconnected}|at={DateTime.Now:HH:mm:ss}";
        lines.Add(txt);
        Say(txt);
        Flush();
        if (disconnected) break;
    }

    bool pass = !disconnected && firstFrameMs >= 0 && firstFrameMs <= 3000 && bad == 0 && maxFf <= 1;
    lines.Add($"IDRDEC-SUMMARY|first={firstFrameMs}|minDec={(minDec == int.MaxValue ? 0 : minDec)}|maxDec={maxDec}"
              + $"|bad={bad}|maxFfmpeg={maxFf}|disconnected={disconnected}|verdict={(pass ? "通过" : "未通过")}");
    Say($"idrdec 结束：首帧 {firstFrameMs}ms、解码最低 {minDec}/s 最高 {maxDec}/s、不达标秒数 {bad}、"
        + $"本次会话 ffmpeg 峰值 {maxFf}、会话{(disconnected ? "已断开" : "存活")}、判定={(pass ? "通过" : "未通过")}");
    Flush();
    pl.Dispose();
    session.Dispose();
    return pass ? 0 : 2;
}

if (mode == "fps")
{
    // 用法：CloseoutCheck fps <host> <port> <token> [settleSec=6] [cycles=1]
    // 帧率切换回归：60 → 90 → 120 → 60。主指标是"发出切换请求到客户端拿到下一帧"的耗时，
    // 副指标是切换窗口内的最大帧间隔（≈客户端画面停住的时间）。全程不注入任何键鼠。
    int settleSec = args.Length > 4 ? int.Parse(args[4]) : 6;
    int cycles = args.Length > 5 ? int.Parse(args[5]) : 1;

    long lastPkt = 0;
    int pktCount = 0;
    session.VideoHandler = p =>
    {
        Interlocked.Increment(ref pktCount);
        Interlocked.Exchange(ref lastPkt, Ms());
    };

    session.SendQuality(60, 0);
    Say($"fps 回归：起点 60，settle={settleSec}s，cycles={cycles}");
    long warmEnd = Ms() + settleSec * 1000L;
    while (Ms() < warmEnd) Thread.Sleep(250);

    void Step(int tier)
    {
        int before = Volatile.Read(ref pktCount);
        long t0 = Ms();
        long prevFrame = t0;
        long firstDelay = -1, gapMax = 0;
        session.SendQuality(tier, 0);
        long winEnd = t0 + 3000;
        while (Ms() < winEnd)
        {
            long cur = Volatile.Read(ref lastPkt);
            if (cur > prevFrame)
            {
                if (firstDelay < 0) firstDelay = cur - t0;
                long gap = cur - prevFrame;
                if (gap > gapMax) gapMax = gap;
                prevFrame = cur;
            }
            Thread.Sleep(2);
        }
        int during = Volatile.Read(ref pktCount) - before;
        lines.Add($"FPS|tier={tier}|elapsedFirstFrame={firstDelay}ms|maxGapMs={gapMax}|framesIn3s={during}|at={DateTime.Now:HH:mm:ss}");
        Say($"切帧率→{tier}fps：首帧 {firstDelay}ms，窗口最大帧间隔 {gapMax}ms，3s 内 {during} 帧");
        Flush();
        Thread.Sleep(settleSec * 1000);
    }

    int[] tiers = { 90, 120, 60 };
    for (int c = 0; c < cycles; c++)
    {
        Say($"—— 第 {c + 1} 轮切档 ——");
        foreach (int t in tiers) Step(t);
    }

    session.SendQuality(60, 0);
    Thread.Sleep(2000);
    session.Dispose();
    Say("fps 回归结束（体面断开，未注入任何输入）");
    return 0;
}

if (mode == "follow")
{
    // 用法：CloseoutCheck follow <host> <port> <token> <W> <H> [nativeW] [nativeH] [holdSec=6]
    // 走"跟随当前显示屏"这条路径（DisplayModeMessage.Follow=1）：按请求尺寸建超级屏，
    // 允许大于物理屏原生。被控端日志里应当出现 gate=VirtualRequired path=TryEnter 与 物理屏已断信号。
    int w = args.Length > 4 ? int.Parse(args[4]) : 3440;
    int h = args.Length > 5 ? int.Parse(args[5]) : 1440;
    int holdSec = args.Length > 8 ? int.Parse(args[8]) : 6;
    if (ack == null || ack.Monitors.Count == 0) { Say("没拿到显示器信息"); return 1; }
    var mon = ack.Monitors[Math.Clamp(ack.ActiveMonitor, 0, ack.Monitors.Count - 1)];
    int nW = args.Length > 6 ? int.Parse(args[6]) : mon.Width;
    int nH = args.Length > 7 ? int.Parse(args[7]) : mon.Height;

    long lastPkt = 0;
    int pktCount = 0;
    session.VideoHandler = p =>
    {
        Interlocked.Increment(ref pktCount);
        Interlocked.Exchange(ref lastPkt, Ms());
    };

    session.SendQuality(60, 0);
    Thread.Sleep(3000);

    int before = Volatile.Read(ref pktCount);
    long t0 = Ms();
    long prevFrame = t0;
    long firstDelay = -1, gapMax = 0;
    session.SendDisplayMode(w, h, follow: 1);
    Say($"跟随当前显示屏 →{w}x{h}（原生 {nW}x{nH}）已发出");
    long winEnd = t0 + holdSec * 1000L;
    while (Ms() < winEnd)
    {
        long cur = Volatile.Read(ref lastPkt);
        if (cur > prevFrame)
        {
            if (firstDelay < 0) firstDelay = cur - t0;
            long gap = cur - prevFrame;
            if (gap > gapMax) gapMax = gap;
            prevFrame = cur;
        }
        Thread.Sleep(2);
    }
    lines.Add($"FOLLOW|request={w}x{h}|native={nW}x{nH}|firstFrame={firstDelay}ms|maxGapMs={gapMax}|frames={Volatile.Read(ref pktCount) - before}|at={DateTime.Now:HH:mm:ss}");
    Say($"跟随结果：首帧 {firstDelay}ms，最大帧间隔 {gapMax}ms，{holdSec}s 内 {Volatile.Read(ref pktCount) - before} 帧");
    Flush();

    // 收尾：发"跟随被控端"=退出超级屏，物理屏接回；然后断开
    Say($"还原：请求回到原生 {nW}x{nH}（跟随被控端）");
    session.SendDisplayMode(nW, nH, follow: 0);
    Thread.Sleep(5000);
    session.SendQuality(60, 0);
    Thread.Sleep(1500);
    session.Dispose();
    Say("follow 结束（体面断开，未注入任何输入）");
    return 0;
}

if (mode == "churn")
{
    // 用法：CloseoutCheck churn <host> <port> <token> <cycles=10> [holdSec=6]
    // 连切回归（P0-A 切档不黑屏 + P0-B ffmpeg 不泄漏 + P1-D 超级屏阶梯）：
    // 单条会话里连切 N 次，分辨率档与帧率档交替；每次记「命令→首帧」耗时与窗口内最大帧间隔。
    // 每行都带 at=时间戳，另一侧可据此对齐采样 ffmpeg 进程数（验收口径：任何时刻 ≤1）。
    int cycles = args.Length > 4 ? int.Parse(args[4]) : 10;
    int holdSec = args.Length > 5 ? int.Parse(args[5]) : 6;
    if (ack == null || ack.Monitors.Count == 0) { Say("没拿到显示器信息"); return 1; }
    var churnMon = ack.Monitors[Math.Clamp(ack.ActiveMonitor, 0, ack.Monitors.Count - 1)];
    int churnNW = churnMon.Width, churnNH = churnMon.Height;

    long lastPkt = 0;
    int pktCount = 0;
    session.VideoHandler = p =>
    {
        Interlocked.Increment(ref pktCount);
        Interlocked.Exchange(ref lastPkt, Ms());
    };

    // 生效模式回执：被控端驱动没有该档时会降级，档位名 ≠ 生效模式时必须留证不许静默。
    // 每一档都原样记进 CHURN2 行，报告里逐项对照。
    var modeAcks = new System.Collections.Concurrent.ConcurrentQueue<string>();
    session.ControlAckReceived += a =>
    {
        if (a.Action == ControlAction.DisplayMode) modeAcks.Enqueue(a.Detail ?? string.Empty);
    };

    session.SendQuality(60, 0);
    Thread.Sleep(4000);
    Say($"churn：原生 {churnNW}x{churnNH}，cycles={cycles}，hold={holdSec}s，起点 60fps");

    // 渲染验收用的"用户实际画面盒"：MENGYAN 现场是 2560×1600@200% 的窗口内画面区 1448×904。
    // 验收口径：渲染面比例 = 编码帧比例，误差 <0.5%；装得下必须 1:1 不缩放。
    const int viewW = 1448;
    const int viewH = 904;

    int wantFps = 60;
    int encW = churnNW, encH = churnNH;
    string lastAck = string.Empty;

    var targets = new (string Name, int W, int H, int Fps)[]
    {
        ("超级屏 3440x1440", 3440, 1440, 60),
        ("帧率 90", 0, 0, 90),
        ("4K 3840x2160", 3840, 2160, 60),
        ("帧率 60", 0, 0, 60),
        ("5K 5120x2880", 5120, 2880, 60),
        ("超宽 2560x1080", 2560, 1080, 60),
        ("8K 7680x4320", 7680, 4320, 60),
        ("1080p 1920x1080", 1920, 1080, 60),
        ($"原生 {churnNW}x{churnNH}", churnNW, churnNH, 60),
        ("帧率 120", 0, 0, 120),
    };

    int discStart = disconnectCount;
    for (int i = 0; i < cycles; i++)
    {
        var t = targets[i % targets.Length];
        int before = Volatile.Read(ref pktCount);
        long t0 = Ms();
        long prevFrame = t0;
        long firstDelay = -1, gapMax = 0;

        if (t.W > 0)
        {
            session.SendDisplayMode(t.W, t.H, follow: 0);
            encW = t.W;
            encH = t.H;
        }
        else
        {
            wantFps = t.Fps;
            session.SendQuality(t.Fps, 0);
        }

        long winEnd = t0 + holdSec * 1000L;
        while (Ms() < winEnd)
        {
            long cur = Volatile.Read(ref lastPkt);
            if (cur > prevFrame)
            {
                if (firstDelay < 0) firstDelay = cur - t0;
                long gap = cur - prevFrame;
                if (gap > gapMax) gapMax = gap;
                prevFrame = cur;
            }
            Thread.Sleep(2);
        }

        int during = Volatile.Read(ref pktCount) - before;
        int disc = disconnectCount - discStart;

        // 回执里报的"真实生效尺寸"优先（降级档会明确写"已切到 A×B"），用它算渲染面比例才对得上真画面。
        while (modeAcks.TryDequeue(out string? ackTxt)) lastAck = ackTxt ?? string.Empty;
        var m = System.Text.RegularExpressions.Regex.Match(lastAck, @"已切到\s*(\d+)×(\d+)");
        if (m.Success
            && int.TryParse(m.Groups[1].Value, out int ackW)
            && int.TryParse(m.Groups[2].Value, out int ackH)
            && ackW > 0 && ackH > 0)
        {
            encW = ackW;
            encH = ackH;
        }

        var (renW, renH) = LanRemote.Shared.Video.RenderSizePolicy.FitInto(encW, encH, viewW, viewH);
        double recvFps = holdSec > 0 ? during / (double)holdSec : 0;
        double ratioSrc = encH > 0 ? (double)encW / encH : 0;
        double ratioRen = renH > 0 ? (double)renW / renH : 0;
        double ratioErr = ratioSrc > 0 ? Math.Abs(ratioRen - ratioSrc) / ratioSrc * 100 : 100;
        bool fpsOk = Math.Abs(recvFps - wantFps) <= wantFps * 0.10;

        lines.Add($"CHURN2|{i + 1}|{t.Name}|target={wantFps}fps|recv={(int)Math.Round(recvFps)}fps|fpsOk={fpsOk}"
                  + $"|enc={encW}x{encH}|render={renW}x{renH}|ratioErr={ratioErr:F2}%|disc={disc}"
                  + $"|firstFrame={firstDelay}ms|maxGapMs={gapMax}|ack={lastAck}|at={DateTime.Now:HH:mm:ss}");
        Say($"#{i + 1} {t.Name}：目标 {wantFps}fps / 收包 {(int)Math.Round(recvFps)}fps（{(fpsOk ? "达标" : "不达标")}），"
            + $"编码 {encW}×{encH} → 渲染 {renW}×{renH}（比例误差 {ratioErr:F2}%），首帧 {firstDelay}ms，"
            + $"{(lastAck.Length > 0 ? $"回执：{lastAck}" : "回执：无")}");
        Flush();
    }

    session.SendDisplayMode(churnNW, churnNH, follow: 0);
    Thread.Sleep(4000);
    session.SendQuality(60, 0);
    Thread.Sleep(1500);
    session.Dispose();
    Say("churn 结束（体面断开，未注入任何输入）");
    return 0;
}

if (mode == "keys")
{
    // 用法：CloseoutCheck keys <host> <port> <token> [holdMs=900]
    // P0-4 被控端侧看门狗用例：按下 Ctrl+Shift（两个修饰键，不碰游戏里的字母键）之后
    // 进程直接硬退出——不 Dispose、不发 Bye、不补任何 key-up，等价于"控制端崩了/被任务管理器杀了"。
    // 期望：被控端 4 秒内发现断链且 PressedInputCount>0 → ReleaseAllInputs，日志打 [WRN] 断链释放。
    int holdMs = args.Length > 4 ? int.Parse(args[4]) : 900;
    if (ack == null) { Say("没握手成功"); return 1; }

    session.SendQuality(60, 0);
    Thread.Sleep(3000);

    session.SendKey(new KeyEvent { Down = true, ScanCode = 0x1D, Extended = false }); // Ctrl
    session.SendKey(new KeyEvent { Down = true, ScanCode = 0x2A, Extended = false }); // Shift
    Say($"已按下 Ctrl(0x1D)+Shift(0x2A)，未释放；{holdMs}ms 后硬退出（不发 key-up、不发 Bye）");
    Thread.Sleep(holdMs);
    Console.Out.Flush();
    Environment.Exit(7); // 直接结束进程：socket 走 FIN 关闭，控制端一侧什么"善后"都没跑
    return 0;
}

if (mode == "heal")
{
    // 用法：CloseoutCheck heal <host> <port> <token> [seconds=120]
    // P0-C（有连接、点击有效但画面不显示）取证：会话在线、持续出图，另一侧杀掉当前 ffmpeg，
    // 本侧按毫秒记录：①杀前 3s 出帧数 ②断流时长（对齐被控端 [视频自愈] 日志） ③恢复后 3s 出帧数。
    // 断流判定 gap>800ms（60fps 正常帧间隔 ~17ms），恢复判定见到下一帧。
    int seconds = args.Length > 4 ? int.Parse(args[4]) : 120;
    if (ack == null) { Say("没握手成功"); return 1; }

    long lastPkt = 0; int pktCount = 0;
    session.VideoHandler = p =>
    {
        Interlocked.Increment(ref pktCount);
        Interlocked.Exchange(ref lastPkt, Ms());
    };

    session.SendQuality(60, 0);
    Thread.Sleep(4000);

    int c0 = Volatile.Read(ref pktCount);
    Thread.Sleep(3000);
    int base3s = Volatile.Read(ref pktCount) - c0;
    Say($"BASELINE|frames3s={base3s}|total={Volatile.Read(ref pktCount)}|at={DateTime.Now:HH:mm:ss.fff}");
    lines.Add($"BASELINE|frames3s={base3s}|at={DateTime.Now:HH:mm:ss.fff}");
    Flush();

    long prevPkt = Volatile.Read(ref lastPkt);
    long t0 = Ms();
    long secTick = Ms();
    int secFrames = 0;
    bool inStall = false;
    long stallStart = 0;
    long maxGap = 0;
    int stallCount = 0;
    long end = Ms() + seconds * 1000L;

    while (Ms() < end && session.IsConnected)
    {
        Thread.Sleep(100);
        long cur = Volatile.Read(ref lastPkt);
        if (cur > prevPkt)
        {
            long gap = cur - prevPkt;
            if (gap > maxGap) maxGap = gap;
            if (inStall)
            {
                inStall = false;
                long stallMs = cur - stallStart;
                Say($"RESUME|stallMs={stallMs}|at={DateTime.Now:HH:mm:ss.fff}");
                lines.Add($"RESUME|stallMs={stallMs}|at={DateTime.Now:HH:mm:ss.fff}");
                int rc = Volatile.Read(ref pktCount);
                Thread.Sleep(3000);
                Say($"AFTER3S|frames3s={Volatile.Read(ref pktCount) - rc}|at={DateTime.Now:HH:mm:ss.fff}");
                lines.Add($"AFTER3S|frames3s={Volatile.Read(ref pktCount) - rc}|at={DateTime.Now:HH:mm:ss.fff}");
                Flush();
                secTick = Ms(); secFrames = 0;
                cur = Volatile.Read(ref lastPkt);
            }
            prevPkt = cur;
            secFrames++;
        }
        else if (!inStall)
        {
            long gapNow = Ms() - prevPkt;
            if (gapNow > 800)
            {
                inStall = true;
                stallStart = prevPkt;
                stallCount++;
                Say($"STALL|#{stallCount}|gapSoFar={gapNow}ms|lastFrameAt={DateTime.Now.AddMilliseconds(-gapNow):HH:mm:ss.fff}|at={DateTime.Now:HH:mm:ss.fff}");
                lines.Add($"STALL|#{stallCount}|gapSoFar={gapNow}ms|at={DateTime.Now:HH:mm:ss.fff}");
                Flush();
            }
        }

        if (Ms() - secTick >= 1000)
        {
            long gapNow2 = Ms() - Volatile.Read(ref lastPkt);
            Say($"TICK|t={(Ms() - t0) / 1000}s|frames1s={secFrames}|total={Volatile.Read(ref pktCount)}|gapNow={gapNow2}ms|maxGap={maxGap}ms|at={DateTime.Now:HH:mm:ss.fff}");
            lines.Add($"TICK|t={(Ms() - t0) / 1000}s|frames1s={secFrames}|gapNow={gapNow2}ms|at={DateTime.Now:HH:mm:ss.fff}");
            secTick = Ms();
            secFrames = 0;
        }
    }

    lines.Add($"HEALSUM|baseline3s={base3s}|maxGapMs={maxGap}|stalls={stallCount}|disc={disconnectCount}|conn={session.IsConnected}");
    Say($"HEALSUM|baseline3s={base3s}|maxGapMs={maxGap}|stalls={stallCount}|disc={disconnectCount}|conn={session.IsConnected}");
    Flush();
    session.Dispose();
    Say("heal 结束（体面断开，未注入任何输入）");
    return 0;
}

if (mode == "push")
{
    // 用法：CloseoutCheck push <host> <port> <token> <本地exe路径>
    // 先用产品自己的文件通道把新包传到被控端 recv，再发 InstallUpdate 让它原地替换。
    string localExe = args.Length > 4 ? args[4] : @"dist\AgentSingle\LanRemote.Agent.exe";
    if (!File.Exists(localExe)) { Say($"包不存在：{localExe}"); return 1; }

    long size = new FileInfo(localExe).Length;
    Say($"上传 {Path.GetFileName(localExe)}（{size / 1024 / 1024} MB）→ 被控端 recv 目录");

    var fc = new FileClient(p => { session.SendFilePayload(p); return true; }, Path.GetTempPath());
    bool done = false, failed = false;
    fc.Progress += pr =>
    {
        if (pr.Direction != FileDirection.Upload) return;
        if (pr.Failed) { failed = true; Say($"上传失败：{pr.Message}"); }
        if (pr.Finished && !pr.Failed) done = true;
    };
    session.FileXferReceived += p => fc.Handle(p);
    Thread.Sleep(500);
    fc.Upload(localExe);

    long upDeadline = Ms() + Math.Max(60_000, size / 1024 / 1024 * 4000);
    while (Ms() < upDeadline && !done && !failed) Thread.Sleep(500);
    lines.Add($"push upload done={done} failed={failed}");
    Flush();
    if (!done)
    {
        Say("上传没完成，放弃本次更新");
        session.Dispose();
        return 1;
    }

    Say("上传完成，发送 InstallUpdate…");
    session.SendControl(ControlAction.InstallUpdate);
    Thread.Sleep(6000);
    session.Dispose();

    long deadline = Ms() + 120_000;
    while (Ms() < deadline)
    {
        Thread.Sleep(3000);
        var probe = new ClientSession();
        HelloAckMessage? back = null;
        probe.HandshakeCompleted += a => back = a;
        bool ok = probe.Connect(host, port, token, monitorIndex: 0, maxFps: 60, clipboardSync: false, requestEncryption: true);
        probe.Dispose();
        if (ok && back != null)
        {
            Say($"被控端已回来：app={back.AppVersion} fps={back.Fps} 屏数={back.Monitors.Count}");
            lines.Add($"push ok app={back.AppVersion}");
            Flush();
            return 0;
        }
        Say("还没回来，继续等…");
    }

    lines.Add("push timeout");
    Flush();
    Say("120 秒内没回来");
    return 1;
}

if (mode == "ready")
{
    Thread.Sleep(3000);
    var native = ack?.Monitors.Count > 0 ? $"{ack.Monitors[ack.ActiveMonitor].Width}x{ack.Monitors[ack.ActiveMonitor].Height}" : "unknown";
    // 每块输出的真读数（Hz 上限就靠它，别再靠 registry 快照猜）
    if (ack is not null)
    {
        for (int i = 0; i < ack.Monitors.Count; i++)
        {
            var m = ack.Monitors[i];
            lines.Add($"输出[{i}] {(m.Primary ? "主屏" : "扩展")} {m.Width}x{m.Height} {m.Hz}Hz {m.Name}");
            Say($"  输出[{i}] {(m.Primary ? "主屏" : "扩展")} {m.Width}x{m.Height} {m.Hz}Hz {m.Name}");
        }
    }

    lines.Add($"app={ack?.AppVersion} codec={ack?.Codec} fps={ack?.Fps} native={native} 屏数={ack?.Monitors.Count} 断链={disconnectCount}");
    Flush();
    Say($"就绪：app={ack?.AppVersion} 原生={native}");
    session.Dispose();
    return 0;
}

if (mode == "pull")
{
    // 用法：CloseoutCheck pull <host> <port> <token> <远端路径> <本地路径>
    // 走产品自己的文件通道把被控端日志拉回本地（诊断被控端侧行为用，不改被控端任何东西）。
    string remotePath = args.Length > 4 ? args[4] : @"E:\Agent\agent.log";
    string localPath = args.Length > 5 ? args[5] : Path.Combine("artifacts", "pulled-agent.log");
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(localPath))!);
    var fc = new LanRemote.Client.FileClient(p => { session.SendFilePayload(p); return true; },
        Path.GetDirectoryName(Path.GetFullPath(localPath))!);
    session.FileXferReceived += fc.Handle;
    bool done = false;
    string? err = null;
    fc.Progress += p =>
    {
        if (p.Finished)
        {
            done = true;
            if (p.Failed) err = p.Message;
        }
    };
    Say($"拉取 {remotePath} → {localPath}");
    fc.Download(remotePath);
    long deadline = Ms() + 180_000;
    while (Ms() < deadline && !done)
    {
        Thread.Sleep(500);
        if (Ms() % 5000 < 500) { }
    }

    if (err is not null) { Say($"拉取失败：{err}"); session.Dispose(); return 1; }
    if (!done) { Say("拉取超时"); session.Dispose(); return 1; }
    var dir = Path.GetDirectoryName(Path.GetFullPath(localPath))!;
    var got = Directory.GetFiles(dir, Path.GetFileName(remotePath), SearchOption.TopDirectoryOnly)
        .OrderByDescending(f => new FileInfo(f).LastWriteTimeUtc).FirstOrDefault();
    Say(got is null ? "没找到落地的文件" : $"已落地 {got}（{new FileInfo(got).Length} 字节）");
    session.Dispose();
    return got is null ? 1 : 0;
}

if (mode == "update")
{
    Say("发送 InstallUpdate（被控端从 recv 里挑最新的包原地替换自己）…");
    session.SendControl(ControlAction.InstallUpdate);
    Thread.Sleep(4000);
    session.Dispose();
    Say("等待被控端重启回来…");
    long deadline = Ms() + 90000;
    while (Ms() < deadline)
    {
        Thread.Sleep(3000);
        var probe = new ClientSession();
        HelloAckMessage? back = null;
        probe.HandshakeCompleted += a => back = a;
        bool ok = probe.Connect(host, port, token, monitorIndex: 0, maxFps: 60, clipboardSync: false, requestEncryption: true);
        probe.Dispose();
        if (ok && back != null)
        {
            Say($"被控端已回来：app={back.AppVersion} fps={back.Fps} 屏数={back.Monitors.Count}");
            lines.Add($"update ok app={back.AppVersion}");
            Flush();
            return 0;
        }
        Say("还没回来，继续等…");
    }
    lines.Add("update timeout");
    Flush();
    Say("90 秒内没回来");
    return 1;
}

// ── smoke ──
int nativeW = ack!.Monitors[ack.ActiveMonitor].Width;
int nativeH = ack.Monitors[ack.ActiveMonitor].Height;
Say($"被控端原生（当前物理输出）：{nativeW}x{nativeH}，恢复判据 fps>={recoverFps}");

Thread.Sleep(4000);
ClearStats();
Thread.Sleep(8000);
var baseline = Snapshot();
int baseAvg = baseline.Count > 0 ? (int)Math.Round(baseline.Average(s => s.Fps)) : 0;
int baseMin = baseline.Count > 0 ? baseline.Min(s => s.Fps) : 0;
lines.Add($"baseline fps 均值={baseAvg} 最低={baseMin} 采样={baseline.Count} 断链={disconnectCount}");
Flush();
Say($"【基线】首屏直采 {nativeW}x{nativeH}：均值 {baseAvg} 最低 {baseMin}");

var results = new List<SwitchResult>();
results.Add(RunStep($"A 门控-等比非原生 {nativeW / 2}x{nativeH / 2}（应 VirtualRequired）",
    () => session.SendDisplayMode(nativeW / 2, nativeH / 2), 14, false));
results.Add(RunStep($"B 门控-回到原生 {nativeW}x{nativeH}（应 DirectPhysical）",
    () => session.SendDisplayMode(nativeW, nativeH), 14, false));

for (int i = 1; i <= 3; i++)
{
    results.Add(RunStep($"C{i} 关闭屏幕 第{i}次（MonitorOff→虚拟屏+熄物理屏）",
        () => session.SendControl(ControlAction.MonitorOff), 12, false));
    results.Add(RunStep($"C{i} 点亮屏幕 第{i}次（MonitorOn→回物理屏）",
        () => session.SendControl(ControlAction.MonitorOn), 12, false));
}

results.Add(RunStep("D 非原生 1280x720（应 VirtualRequired）",
    () => session.SendDisplayMode(1280, 720), 12, false));
results.Add(RunStep($"E 回到原生 {nativeW}x{nativeH}",
    () => session.SendDisplayMode(nativeW, nativeH), 12, false));

foreach (var r in results)
{
    lines.Add($"{r.Name} | 首拍={r.FirstFps} 最低={r.MinFps} 均值={r.AvgFps} 恢复={(r.RecoverMs < 0 ? "未恢复" : r.RecoverMs + "ms")} 断链={r.Disconnects}");
}
lines.Add($"总断链={disconnectCount}");
Flush();
Say($"结果已写入 {writePath}");
session.Dispose();
return 0;

readonly struct Sample
{
    public Sample(int atMs, int fps, int kbps, int queue, int capUs, int encUs)
    {
        AtMs = atMs; Fps = fps; Kbps = kbps; Queue = queue; CapUs = capUs; EncUs = encUs;
    }
    public int AtMs { get; }
    public int Fps { get; }
    public int Kbps { get; }
    public int Queue { get; }
    public int CapUs { get; }
    public int EncUs { get; }
}

sealed class SwitchResult
{
    public string Name = string.Empty;
    public int CommandAtMs;
    public int FirstFps = -1;
    public int MinFps = -1;
    public int AvgFps = -1;
    public int RecoverMs = -1;
    public int Disconnects;
    public List<Sample> Samples = new();
}

/// <summary>无头测量面：只计数，不画。真解码仍走 H264Decoder（ffmpeg 子进程），只是没有真实上屏。</summary>
sealed class CellSurface : IVideoSurface
{
    public long Frames;
    public int SizeW;
    public int SizeH;
    /// <summary>本次测量发出命令时刻（TickCount64）；只认 pts ≥ 它的帧为"新画面首帧"。</summary>
    public long CmdTick;
    public long FirstNewTicks;
    public void OnVideoSize(int streamW, int streamH, int renderW, int renderH) { SizeW = renderW; SizeH = renderH; }
    public void OnFrame(byte[] bgra, int length, int x, int y, int width, int height, uint ptsMs,
        uint frameSeq = 0, uint captureMs = 0, uint encodeOutMs = 0, long arriveTicks = 0)
    {
        Interlocked.Increment(ref Frames);
        if (CmdTick > 0 && Interlocked.Read(ref FirstNewTicks) == 0 && ptsMs != 0
            && unchecked((uint)ptsMs) >= unchecked((uint)CmdTick))
        {
            Interlocked.Exchange(ref FirstNewTicks, Environment.TickCount64);
        }
        try { if (bgra != null) System.Buffers.ArrayPool<byte>.Shared.Return(bgra); } catch { }
    }
    public void OnVideoLatency(int milliseconds) { }
}

sealed class CellRec
{
    public string Name = string.Empty;
    public int FirstFrameMs = -1;
    public double PktPerSec;       // 稳态（窗口后半段均值）
    public double DecFps;          // 稳态（窗口后半段均值）
    public double PktAvg;
    public double DecAvg;
    public long DropOldest;
    public long DropResync;
    public long DropLate;
    public int Disconnects;
    public int AgentFps = -1;
    public int AgentQueue = -1;
    public int AgentKbps = -1;
    public int WindowMs;
    public double CpuPct;
    public string S3Ms = "n/a";
    public string S4Ms = "n/a";
    public int SizeW;
    public int SizeH;
    public string Series = string.Empty;

    public string ToLine(int fpsTier, int resW, int resH) =>
        $"res={resW}x{resH}|fps={fpsTier}|rec={Name}|first={FirstFrameMs}|pkt={PktPerSec:F1}|dec={DecFps:F1}" +
        $"|pktAvg={PktAvg:F1}|decAvg={DecAvg:F1}" +
        $"|dropOldest={DropOldest}|dropResync={DropResync}|dropLate={DropLate}|disc={Disconnects}" +
        $"|agentFps={AgentFps}|agentQueue={AgentQueue}|kbps={AgentKbps}|cpu={CpuPct:F1}|s3={S3Ms}|s4={S4Ms}" +
        $"|out={SizeW}x{SizeH}|win={WindowMs}|series={Series}";
}



