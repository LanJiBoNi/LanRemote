using System.Diagnostics;
using System.Net.Sockets;
using LanRemote.Shared;

// 无头冒烟测试：独立实现的客户端，用来验证协议与编码链路
// 用法：SmokeTest [host] [port] [token] [seconds] [fps]

string host = args.Length > 0 ? args[0] : "127.0.0.1";
int port = args.Length > 1 ? int.Parse(args[1]) : 8799;
string token = args.Length > 2 ? args[2] : "TEST2345";
int seconds = args.Length > 3 ? int.Parse(args[3]) : 6;
int requestFps = args.Length > 4 ? int.Parse(args[4]) : 60;

// 硬规则：LAN 是主控机，严禁把本机当被控端/回环自测。指向本机默认拒绝，确需回环须显式 --allow-local。
if ((host is "127.0.0.1" or "localhost" or "::1")
    && Environment.MachineName.Equals("LAN", StringComparison.OrdinalIgnoreCase)
    && !args.Contains("--allow-local"))
{
    Console.WriteLine("[拒绝] 当前主机是 LAN（主控机）：硬规则禁止把本机当被控端/回环自测。");
    Console.WriteLine("       请把目标指向 MENGYAN；确需本机回环请显式加 --allow-local。");
    return 2;
}

var ffmpegPath = FfmpegLocator.Locate(null);
Console.WriteLine($"ffmpeg: {ffmpegPath ?? "(未找到)"}");

using var tcp = new TcpClient { NoDelay = true, ReceiveBufferSize = 1 << 20 };
tcp.Connect(host, port);
var stream = tcp.GetStream();
Console.WriteLine($"已连接 {host}:{port}");

byte[] sessionKey;
HelloAckMessage ack;

using (var raw = new FramedConnection(stream, null, leaveOpen: true))
{
    var buffer = new MessageBuffer();
    if (!raw.TryRead(buffer) || buffer.Type != MessageType.Challenge)
    {
        Console.WriteLine("失败：未收到 Challenge");
        return 1;
    }

    var challenge = ChallengeMessage.Parse(buffer.Span);
    sessionKey = Auth.DeriveKey(token, challenge.Salt);
    var response = Auth.ComputeResponse(sessionKey, challenge.Nonce);

    var hello = new HelloMessage
    {
        Version = ProtocolInfo.Version,
        MonitorIndex = 0,
        PreferredCodec = VideoCodec.H264,
        MaxFps = (byte)Math.Clamp(requestFps, 1, 240),
        Flags = 1,
        Response = response,
    };

    if (!raw.TryWrite(MessageType.Hello, hello.Serialize()))
    {
        Console.WriteLine("失败：发送 Hello 中断");
        return 1;
    }

    if (!raw.TryRead(buffer) || buffer.Type != MessageType.HelloAck)
    {
        Console.WriteLine("失败：未收到 HelloAck");
        return 1;
    }

    ack = HelloAckMessage.Parse(buffer.Span);
    Console.WriteLine($"HelloAck: status={ack.Status} host={ack.HostName} codec={ack.Codec} fps={ack.Fps} 加密={ack.Encrypted}");
    foreach (var monitor in ack.Monitors)
    {
        Console.WriteLine($"  显示器 {monitor}");
    }

    if (ack.Status != HelloStatus.Ok)
    {
        Console.WriteLine($"失败：{ack.Message}");
        return 1;
    }
}

using var conn = new FramedConnection(stream, ack.Encrypted ? sessionKey : null);

var active = ack.Monitors[ack.ActiveMonitor >= 0 && ack.ActiveMonitor < ack.Monitors.Count ? ack.ActiveMonitor : 0];
int width = active.Width & ~1;
int height = active.Height & ~1;
Console.WriteLine($"捕获分辨率：{width}x{height}");

// ── 起解码器 ──
Process? decoder = null;
Stream? decoderIn = null;
byte[]? latestFrame = null;
byte[]? rawFrame = null;
int frameCount = 0;
var frameLock = new object();

if (ack.Codec == VideoCodec.H264 && ffmpegPath != null)
{
    string decodeArgs =
        "-hide_banner -loglevel error -nostdin -hwaccel auto " +
        "-probesize 65536 -analyzeduration 0 -flags low_delay " +
        "-f h264 -i pipe:0 -fps_mode passthrough -f rawvideo -pix_fmt bgra pipe:1";

    decoder = Process.Start(new ProcessStartInfo(ffmpegPath, decodeArgs)
    {
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
    });

    decoder!.ErrorDataReceived += (_, e) =>
    {
        if (!string.IsNullOrWhiteSpace(e.Data)) Console.WriteLine($"  [decoder] {e.Data}");
    };
    decoder.BeginErrorReadLine();

    decoderIn = decoder.StandardInput.BaseStream;
    var decoderOut = decoder.StandardOutput.BaseStream;

    _ = Task.Run(() =>
    {
        int frameSize = width * height * 4;
        var buffers = new[] { new byte[frameSize], new byte[frameSize] };
        int current = 0;

        while (true)
        {
            var frame = buffers[current];
            int offset = 0;
            while (offset < frameSize)
            {
                int read;
                try
                {
                    read = decoderOut.Read(frame, offset, frameSize - offset);
                }
                catch
                {
                    return;
                }

                if (read <= 0) return;
                offset += read;
            }

            lock (frameLock)
            {
                latestFrame = frame;
                frameCount++;
            }

            current ^= 1;
        }
    });
}

// ── 收包 ──
long start = Environment.TickCount64;
long deadline = start + seconds * 1000L;
long videoMessages = 0;
long videoBytes = 0;
long keyframes = 0;
var statsSeen = new List<string>();
var recv = new MessageBuffer();
var pingTimer = Stopwatch.StartNew();
long lastReport = Environment.TickCount64;
long lastBytes = 0;
bool sentInputs = false;

string dumpDir = Path.Combine(AppContext.BaseDirectory, "smoke");
Directory.CreateDirectory(dumpDir);
string dumpPath = Path.Combine(dumpDir, "stream.h264");
FileStream? dumpStream = new FileStream(dumpPath, FileMode.Create, FileAccess.Write, FileShare.Read);

while (Environment.TickCount64 < deadline)
{
    // 中途发一次输入，验证注入通路不炸
    if (!sentInputs && Environment.TickCount64 - start > 1500)
    {
        conn.TryWrite(MessageType.InputMouse, new MouseEvent { Action = MouseAction.Move, X = 100, Y = 100 }.Serialize());
        conn.TryWrite(MessageType.InputKey, new KeyEvent { Down = true, ScanCode = 0x2A, Extended = false }.Serialize());
        conn.TryWrite(MessageType.InputKey, new KeyEvent { Down = false, ScanCode = 0x2A, Extended = false }.Serialize());
        sentInputs = true;
        Console.WriteLine("已发送测试输入（鼠标移动 + Shift 按下/抬起）");
    }

    if (pingTimer.ElapsedMilliseconds > 1000)
    {
        pingTimer.Restart();
        var w = new SpanWriter(8);
        w.I64(Environment.TickCount64);
        conn.TryWrite(MessageType.Ping, w.Span);
    }

    if (!conn.TryRead(recv)) break;

    switch (recv.Type)
    {
        case MessageType.Video:
            videoMessages++;
            videoBytes += recv.Length;
            var header = VideoPacketHeader.Parse(recv.Span);
            if (header.Keyframe) keyframes++;
            if (videoMessages <= 6 || header.Keyframe)
            {
                Console.WriteLine($"  [包 #{videoMessages}] codec={header.Codec} key={header.Keyframe} " +
                                  $"len={recv.Length} 首字节={recv.Span[header.DataOffset]:X2} " +
                                  $"第二字节={recv.Span[header.DataOffset + 1]:X2}");
            }
            if (header.Codec == VideoCodec.H264)
            {
                try
                {
                    dumpStream?.Write(recv.Span[header.DataOffset..]);
                    decoderIn?.Write(recv.Span[header.DataOffset..]);
                    decoderIn?.Flush();
                }
                catch
                {
                    // 解码器已退出
                }
            }
            else if (header.Codec == VideoCodec.RawBgra)
            {
                // 兜底通路：把差分矩形贴到整帧缓冲上
                lock (frameLock)
                {
                    int frameSize = width * height * 4;
                    rawFrame ??= new byte[frameSize];

                    var data = recv.Span[header.DataOffset..];
                    for (int row = 0; row < header.Height; row++)
                    {
                        int sourceOffset = row * header.Width * 4;
                        int targetOffset = ((header.Y + row) * width + header.X) * 4;
                        if (sourceOffset + header.Width * 4 > data.Length) break;
                        if (targetOffset + header.Width * 4 > rawFrame.Length) break;
                        data.Slice(sourceOffset, header.Width * 4).CopyTo(rawFrame.AsSpan(targetOffset));
                    }

                    latestFrame = rawFrame;
                    frameCount++;
                }
            }
            break;

        case MessageType.Pong:
            {
                var r = new SpanReader(recv.Span);
                long sent = (long)r.U64();
                Console.WriteLine($"往返时延：{Environment.TickCount64 - sent} ms");
                break;
            }

        case MessageType.Stats:
            var stats = StatsMessage.Parse(recv.Span);
            statsSeen.Add($"编码端 {stats.Fps}fps / {stats.BitrateKbps}kbps");
            break;

        case MessageType.HelloAck:
            Console.WriteLine("收到新的 HelloAck（可能切换了显示器）");
            break;

        case MessageType.Bye:
            Console.WriteLine("被控端关闭连接");
            break;
    }

    long now = Environment.TickCount64;
    if (now - lastReport >= 2000)
    {
        long deltaBytes = conn.BytesReceived - lastBytes;
        lastBytes = conn.BytesReceived;
        int decoded;
        lock (frameLock) decoded = frameCount;
        Console.WriteLine($"[{now - start}ms] 视频包={videoMessages} 帧={decoded} " +
                          $"下行={(deltaBytes / 1024.0 / 2):F1} KB/s 平均包={videoBytes / Math.Max(1, videoMessages)}B");
        lastReport = now;
    }
}

// ── 落盘验证 ──
string outDir = Path.Combine(AppContext.BaseDirectory, "smoke");
Directory.CreateDirectory(outDir);

int totalFrames;
lock (frameLock) totalFrames = frameCount;

Console.WriteLine();
Console.WriteLine($"=== 结果 === 视频包 {videoMessages}，解码帧 {totalFrames}，累计 {videoBytes / 1024.0 / 1024.0:F1} MB");
foreach (var s in statsSeen.TakeLast(3)) Console.WriteLine($"  {s}");

if (latestFrame != null)
{
    string rawPath = Path.Combine(outDir, "frame.raw");
    File.WriteAllBytes(rawPath, latestFrame);

    string pngPath = Path.Combine(outDir, "frame.png");
    if (ffmpegPath != null)
    {
        var convert = Process.Start(new ProcessStartInfo(ffmpegPath,
            $"-y -hide_banner -loglevel error -f rawvideo -pix_fmt bgra -s {width}x{height} -i \"{rawPath}\" -frames:v 1 \"{pngPath}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        convert?.WaitForExit(15000);
        Console.WriteLine($"样张：{pngPath} ({(File.Exists(pngPath) ? new FileInfo(pngPath).Length / 1024 + " KB" : "生成失败")})");
    }

    long sum = 0;
    int samples = 0;
    for (int i = 0; i < latestFrame.Length; i += 4001)
    {
        sum += latestFrame[i];
        samples++;
    }
    double average = sum / (double)Math.Max(1, samples);
    Console.WriteLine($"平均亮度（抽样）：{average:F1} {(average < 2 ? "→ 画面接近全黑，可能抓屏失败" : "→ 画面有内容")}");

    File.Delete(rawPath);
}
else
{
    Console.WriteLine("!! 没有解码出任何帧");
}

dumpStream?.Dispose();

conn.TryWrite(MessageType.Bye, ReadOnlySpan<byte>.Empty);
try { decoder?.Kill(true); } catch { /* 忽略 */ }
return totalFrames > 0 ? 0 : 2;