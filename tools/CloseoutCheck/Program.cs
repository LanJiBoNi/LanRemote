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
int recoverFps = args.Length > 4 ? int.Parse(args[4]) : 50;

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

if (!Connect()) return 1;

var writePath = Path.Combine(AppContext.BaseDirectory, "closeout-result.txt");
var lines = new List<string>();
void Flush()
{
    File.WriteAllLines(writePath, lines);
}
lines.Add($"mode={mode} host={host}:{port} at={DateTime.Now:yyyy-MM-dd HH:mm:ss}");
Flush();

if (mode == "ready")
{
    Thread.Sleep(3000);
    var native = ack?.Monitors.Count > 0 ? $"{ack.Monitors[ack.ActiveMonitor].Width}x{ack.Monitors[ack.ActiveMonitor].Height}" : "unknown";
    lines.Add($"app={ack?.AppVersion} codec={ack?.Codec} fps={ack?.Fps} native={native} 屏数={ack?.Monitors.Count} 断链={disconnectCount}");
    Flush();
    Say($"就绪：app={ack?.AppVersion} 原生={native}");
    session.Dispose();
    return 0;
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

