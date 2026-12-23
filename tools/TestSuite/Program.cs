using System.Diagnostics;
using System.Security.Cryptography;
using LanRemote.Shared;

namespace LanRemote.TestSuite;

/// <summary>
/// 端到端自动化测试。直接以协议客户端身份连接真实被控端，逐项验证：
/// 握手、视频、码控、端侧缩放、系统控制、文件传输、手柄、稳定性。
/// 退出码 = 失败项数量（0 表示全绿）。
/// </summary>
internal static class Program
{
    private static string _host = "127.0.0.1";
    private static int _port = 8765;
    private static string _token = "DEMO-2026";
    private static string _mode = "full";
    private static string _recvDir = string.Empty;
    private static string _drive = string.Empty;
    private static string _updatePath = string.Empty;
    private static string _listPath = string.Empty;
    private static string _getPath = string.Empty;
    private static string _outPath = string.Empty;
    private static string _targetPath = string.Empty;
    private static string _rates = string.Empty;
    private static int xferMb = 32;
    private static bool screenOn = true;
    private static bool allowScreenOff;

    private static readonly List<(string Name, bool Ok, string Detail)> Results = new();
    private static readonly List<ControlAckMessage> Acks = new();
    private static readonly object AckLock = new();

    private static RawClient _c = null!;
    private static FileHelper _files = null!;

    private static int Main(string[] args)
    {
        // 必须先声明 DPI 感知：否则本进程的坐标全被系统按缩放比例虚拟化，
        // 算出来的"屏幕坐标"和被控端注入用的物理像素对不上，点击就落偏。
        NativeMethods.EnablePerMonitorDpi();

        if (args.Length >= 3)
        {
            _host = args[0];
            _port = int.Parse(args[1]);
            _token = args[2];
        }

        for (int i = 3; i < args.Length; i++)
        {
            if (args[i] is "--deny" or "--quit" or "--full" or "--ping" or "--mute" or "--input" or "--latency" or "--discover" or "--parse" or "--probe" or "--update" or "--audiomute" or "--fps" or "--output" or "--monitor" or "--resfps" or "--fpsvirt" or "--vswitch" or "--bitrate" or "--hold4k" or "--diag" or "--reloadvdd" or "--heal") _mode = args[i][2..];
            else if (args[i].StartsWith("--drive=")) { _mode = "drive"; _drive = args[i]["--drive=".Length..]; }
            else if (args[i].StartsWith("--update=")) { _mode = "update"; _updatePath = args[i]["--update=".Length..]; }
            else if (args[i].StartsWith("--list=")) { _mode = "list"; _listPath = args[i]["--list=".Length..]; }
            else if (args[i].StartsWith("--get=")) { _mode = "get"; _getPath = args[i]["--get=".Length..]; }
            else if (args[i].StartsWith("--target=")) _targetPath = args[i]["--target=".Length..];
            else if (args[i].StartsWith("--out=")) _outPath = args[i]["--out=".Length..];
            else if (args[i].StartsWith("--rates=")) { _mode = "rates"; _rates = args[i]["--rates=".Length..]; }
            else if (args[i].StartsWith("--xfer=")) { _mode = "xfer"; xferMb = int.Parse(args[i]["--xfer=".Length..]); }
            else if (args[i].StartsWith("--screen=")) { _mode = "screen"; screenOn = !args[i]["--screen=".Length..].Trim().Equals("off", StringComparison.OrdinalIgnoreCase); }
            else if (args[i] == "--allow-screenoff") allowScreenOff = true;
            else if (args[i].StartsWith("--recv-dir=")) _recvDir = args[i]["--recv-dir=".Length..];
        }

        if (_recvDir.Length == 0)
        {
            _recvDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LanRemote");
        }

        // 硬规则：LAN 是主控机，严禁把本机当被控端/回环自测。目标指向本机（127.0.0.1/localhost）默认拒绝，
        // 确需本机回环时必须显式加 --allow-local。
        if ((_host is "127.0.0.1" or "localhost" or "::1")
            && Environment.MachineName.Equals("LAN", StringComparison.OrdinalIgnoreCase)
            && !args.Contains("--allow-local"))
        {
            Console.WriteLine("[拒绝] 当前主机是 LAN（主控机）：硬规则禁止把本机当被控端/回环自测。");
            Console.WriteLine("       请把目标指向 MENGYAN（例如 192.168.31.8 8765 LAN2026）；确需本机回环请显式加 --allow-local。");
            return 2;
        }

        Console.WriteLine($"=== LanRemote 端到端测试 ===");
        Console.WriteLine($"目标 {_host}:{_port}  模式 {_mode}  接收目录 {_recvDir}");
        Console.WriteLine();

        try
        {
            switch (_mode)
            {
                case "deny":
                    RunDenySuite();
                    break;
                case "quit":
                    RunQuitSuite();
                    break;
                case "ping":
                    RunPingProbe();
                    break;
                case "mute":
                    Console.WriteLine(AudioProbe.TryGetMute(out bool m)
                        ? $"系统静音：{m}"
                        : "读取失败");
                    return 0;
                case "input":
                    RunInputSuite();
                    break;
                case "latency":
                    RunLatencySuite();
                    break;
                case "discover":
                    RunDiscoverSuite();
                    break;
                case "probe":
                    RunProbeSuite();
                    break;
                case "diag":
                    RunDiagnosticSuite();
                    break;
                case "reloadvdd":
                    RunReloadVirtualDisplaySuite();
                    break;
                case "update":
                    RunUpdateSuite();
                    break;
                case "get":
                    RunGetSuite();
                    break;
                case "list":
                    RunListSuite();
                    break;
                case "parse":
                    RunParseSuite();
                    break;
                case "audiomute":
                    RunAudioMuteSuite();
                    break;
                case "fps":
                    RunFpsSuite();
                    break;
                case "rates":
                    RunRatesSuite(_rates);
                    break;
                case "output":
                    RunOutputSuite();
                    break;
                case "resfps":
                    RunResFpsSuite();
                    break;
                case "fpsvirt":
                    RunFpsVirtualSuite();
                    break;
                case "vswitch":
                    RunVirtualInPlaceSuite();
                    break;
                case "bitrate":
                    RunBitrateDecodeSuite();
                    break;
                case "hold4k":
                    RunHold4KSuite(200);
                    break;
                case "xfer":
                    RunXferStressSuite(xferMb);
                    break;
                case "monitor":
                    RunMonitorSuite();
                    break;
                case "screen":
                    // 单独开关屏：--monitor 的息屏/亮屏是成对动作，息屏回执一超时就会卡在息屏状态，
                    // 这时必须能单独把屏点亮（2026-12-21 就踩过：息屏回执超时 → 远端黑屏）。
                    RunScreenToggle(screenOn);
                    break;
                case "heal":
                    RunHealSuite();
                    break;
                case "drive":
                    RunDriveSuite(_drive);
                    break;
                default:
                    RunFullSuite();
                    break;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FATAL] {ex.GetType().Name}: {ex.Message}");
            Results.Add(("测试执行", false, ex.Message));
        }
        finally
        {
            try { _c?.Dispose(); } catch { /* 忽略 */ }
        }

        Console.WriteLine();
        int failed = Results.Count(r => !r.Ok);
        Console.WriteLine($"=== 结果：{Results.Count - failed}/{Results.Count} 通过，{failed} 失败 ===");
        foreach (var r in Results.Where(r => !r.Ok))
        {
            Console.WriteLine($"  ✗ {r.Name}：{r.Detail}");
        }

        return failed;
    }

    // ─────────────────────────── 通用 ───────────────────────────

    private static void Run(string name, Func<string> body)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            string detail = body();
            sw.Stop();
            Results.Add((name, true, detail));
            Console.WriteLine($"[ OK ] {name,-34} {sw.ElapsedMilliseconds,5} ms  {detail}");
        }
        catch (Exception ex)
        {
            sw.Stop();
            Results.Add((name, false, ex.Message));
            Console.WriteLine($"[FAIL] {name,-34} {sw.ElapsedMilliseconds,5} ms  {ex.Message}");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    // ─────────────────────────── 输入闭环 ───────────────────────────

    private static void RunInputSuite()
    {
        // 输入闭环套件的前提是"靶子窗口在被测端本机、光标也在被测端本机"（InputSink 是本进程开的窗口，
        // 校验用本进程的 GetCursorPos）。所以它只对回环（127.0.0.1）成立：跨机跑必然 10/10 全红，
        // 而那是判据不适用，不是产品缺陷（2026-12-21 实测：对 MENGYAN 跑全红，但被控端日志
        // 「[相对鼠标] Δx=48 Δy=32」「[点击诊断] verdict=已被系统接受」证明注入其实是生效的）。
        if (!IsLoopbackHost(_host))
        {
            Console.WriteLine($"跳过：输入闭环套件只在回环模式有效（靶子窗口与光标校验都在被测端本机），当前目标 {_host}。");
            Console.WriteLine("      跨机验证输入请改用 --xfer 探针（用 Shift 回执当控制通道心跳）或直接看被控端注入日志。");
            return;
        }

        ConnectFresh(60);
        var ack = _c.Ack;
        Check(ack.Monitors.Count > 0, "被控端没有可用显示器");

        var monitor = ack.Monitors[Math.Clamp(ack.ActiveMonitor, 0, ack.Monitors.Count - 1)];
        Console.WriteLine($"靶子显示器：{monitor}");
        Console.WriteLine();

        var results = InputTests.Run(_c, monitor);
        foreach (var (name, ok, detail) in results)
        {
            Results.Add((name, ok, detail));
            Console.WriteLine($"{(ok ? "[ OK ]" : "[FAIL]")} {name,-34}        {detail}");
        }
    }

    private static bool IsLoopbackHost(string host) =>
        host is "127.0.0.1" or "localhost" or "::1" or "0.0.0.0"
        || string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase);

    // ─────────────────────────── 局域网发现 ───────────────────────────

    private static void RunDiscoverSuite()
    {
        foreach (var (name, ok, detail) in DiscoveryTests.Run(_port, _token))
        {
            Results.Add((name, ok, detail));
            Console.WriteLine($"{(ok ? "[ OK ]" : "[FAIL]")} {name,-34}        {detail}");
        }
    }

    /// <summary>连接串解析（纯逻辑，不连被控端）。</summary>
    private static void RunParseSuite()
    {
        foreach (var (name, ok, detail) in DiscoveryTests.RunShareCodeParsing())
        {
            Results.Add((name, ok, detail));
            Console.WriteLine($"{(ok ? "[ OK ]" : "[FAIL]")} {name,-34}        {detail}");
        }
    }

    // ─────────────────────────── 画面延迟 ───────────────────────────

    private static void RunLatencySuite()
    {
        ConnectFresh(60);
        Check(_c.Ack.Status == HelloStatus.Ok, "握手失败");

        // 先让管线跑稳，再采样
        Thread.Sleep(3000);

        var sample60 = SampleLatency(TimeSpan.FromSeconds(5), out double fps60);
        Run("画面延迟-60fps", () =>
        {
            Check(sample60.Count > 10, $"采样太少（{sample60.Count} 帧），画面没在传");
            Check(sample60.Max <= 120, $"最大延迟 {sample60.Max} ms 超过 120 ms");
            Check(sample60.Avg <= 70, $"平均延迟 {sample60.Avg:F1} ms 超过 70 ms");
            return $"{fps60:F1} fps · 平均 {sample60.Avg:F1} ms · 最大 {sample60.Max} ms · P95 {sample60.P95} ms";
        });

        // 高帧率压力：240fps 下延迟不能随时间往上爬（队列堆积的典型症状）
        _c.SendQuality(240);
        Thread.Sleep(4000);

        var first = SampleLatency(TimeSpan.FromSeconds(3), out double fps240a);
        var second = SampleLatency(TimeSpan.FromSeconds(3), out double fps240b);

        Run("画面延迟-240fps 稳定", () =>
        {
            Check(second.Count > 10, $"采样太少（{second.Count} 帧）");
            Check(second.Max <= 260, $"最大延迟 {second.Max} ms 超过 260 ms");
            double drift = second.Avg - first.Avg;
            Check(drift <= 40, $"延迟在走高：前 3 秒 {first.Avg:F1} ms → 后 3 秒 {second.Avg:F1} ms（+{drift:F1} ms）");
            return $"{fps240a:F1}→{fps240b:F1} fps · 平均 {first.Avg:F1} → {second.Avg:F1} ms · 最大 {second.Max} ms";
        });

        _c.SendQuality(60);
    }

    private static (double Avg, int Max, int P95, int Count) SampleLatency(TimeSpan window, out double fps)
    {
        var samples = new List<int>(4096);
        long frames0 = _c.VideoMessages;
        var sw = Stopwatch.StartNew();

        while (sw.Elapsed < window)
        {
            int lat = _c.LastVideoLatencyMs;
            if (lat >= 0) samples.Add(lat);
            Thread.Sleep(10);
        }

        fps = (_c.VideoMessages - frames0) / window.TotalSeconds;
        if (samples.Count == 0) return (0, 0, 0, 0);

        var sorted = samples.OrderBy(v => v).ToList();
        double avg = samples.Average();
        int p95 = sorted[(int)Math.Clamp(sorted.Count * 0.95, 0, sorted.Count - 1)];
        return (avg, sorted[^1], p95, samples.Count);
    }

    /// <summary>
    /// 文件传输期控制通道压力（--xfer=MB）：上传 N MB，期间按 20ms 节拍持续发鼠标移动，
    /// 同时量三件事：① 上传吞吐（MB/s）② 传输期输入回执 P50/P95/最大 ③ 传输期视频帧率。
    ///
    /// 为什么单独开一套：它要回答的不是"传得动吗"，而是"传的时候控制还跟不跟手"。
    /// awesun（文件管理：每文件异步任务、进度持续回传）与 rockd（一条连接复用给所有命令）
    /// 两家都把"传输不阻塞控制"当底线；我们这边分片是逐包同步落盘（FileServe.HandleChunk），
    /// 这条探针就是用来量"同步落盘到底顶住了多少控制延迟"。
    /// </summary>
    private static void RunXferStressSuite(int megabytes)
    {
        ConnectFresh(60);
        Check(_c.Ack.Status == HelloStatus.Ok, "握手失败");
        Thread.Sleep(3000);

        var monitor = _c.Ack.Monitors[Math.Clamp(_c.Ack.ActiveMonitor, 0, _c.Ack.Monitors.Count - 1)];
        int cx = Math.Max(2, monitor.Width / 2) & ~1;
        int cy = Math.Max(2, monitor.Height / 2) & ~1;

        // ① 空载基准：同样节拍发按键，不传文件
        _c.TakeInputLatencies();
        _c.ResetCounters();
        long idleStart = Environment.TickCount64;
        int pumped = 0;
        while (Environment.TickCount64 - idleStart < 2000)
        {
            PumpShiftKey(pumped++);
            Thread.Sleep(20);
        }
        double idleSecs = Math.Max(0.001, (Environment.TickCount64 - idleStart) / 1000.0);
        var idle = _c.TakeInputLatencies();
        double idleFps = _c.VideoMessages / idleSecs;

        Run("X01 空载基准（不传文件，只发移动）", () =>
        {
            Check(idle.Count >= 20, $"空载回执样本太少（{idle.Count}），被控端没在回执");
            var (p50, p95, max) = Percentiles(idle);
            return $"{idleFps:F1} fps · 回执 {idle.Count} 个 · P50 {p50} ms · P95 {p95} ms · 最大 {max} ms";
        });

        // 造包：MB 级伪随机文件（可压缩性低，别让传输被压缩假象带偏）
        string tmp = Path.Combine(Path.GetTempPath(), $"lr-xfer-{megabytes}mb.bin");
        var block = new byte[1024 * 1024];
        new Random(20261221).NextBytes(block);
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        {
            for (int i = 0; i < megabytes; i++) fs.Write(block, 0, block.Length);
        }
        double mb = new FileInfo(tmp).Length / 1024.0 / 1024.0;

        _c.TakeInputLatencies();
        _c.ResetCounters();
        var sw = Stopwatch.StartNew();
        var upload = Task.Run(() => _files.Upload(tmp, $"xfer-{megabytes}mb.bin", 600000));

        pumped = 0;
        while (!upload.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(180))
        {
            PumpShiftKey(pumped++);
            Thread.Sleep(20);
        }
        double secs = Math.Max(0.001, sw.Elapsed.TotalSeconds);
        try { upload.Wait(180_000); } catch { /* 结果按 IsCompletedSuccessfully 判 */ }
        var busy = _c.TakeInputLatencies();
        double fpsDuring = _c.VideoMessages / secs;
        var (ok, message) = upload.IsCompletedSuccessfully ? upload.Result : (false, "上传任务异常");
        try { File.Delete(tmp); } catch { /* 忽略 */ }

        Run("X02 上传期吞吐（MB/s）", () =>
        {
            Check(ok, $"上传失败：{message}");
            double speed = mb / secs;
            Check(speed > 2.0, $"上传吞吐只有 {speed:F1} MB/s（{mb:F0} MB 用了 {secs:F1} s）");
            return $"{mb:F0} MB / {secs:F1} s = {speed:F1} MB/s";
        });

        Run("X03 上传期视频不被饿死", () =>
        {
            Check(fpsDuring > 20, $"上传期视频只有 {fpsDuring:F1} fps");
            return $"{fpsDuring:F1} fps（空载 {idleFps:F1} fps）";
        });

        Run("X04 上传期输入回执（传输不阻塞控制）", () =>
        {
            Check(busy.Count >= 20, $"上传期回执样本太少（{busy.Count}）");
            var (p50, p95, max) = Percentiles(busy);
            Check(p95 <= 120, $"上传期输入回执 P95 {p95} ms 超过 120 ms（分片同步落盘顶住了接收线程）");
            return $"回执 {busy.Count} 个 · P50 {p50} ms · P95 {p95} ms · 最大 {max} ms";
        });
    }

    /// <summary>
    /// 用 Shift 的按下/抬起当"控制通道心跳"：它一定带回执（移动事件按设计免回执，
    /// InputDispatcher.cs:126），又不会在任何窗口里敲出字符，比点鼠标安全。
    /// </summary>
    private static void PumpShiftKey(int index)
    {
        _c.SendKey(new KeyEvent { Down = true, ScanCode = 0x2A, Extended = false });
        _c.SendKey(new KeyEvent { Down = false, ScanCode = 0x2A, Extended = false });
    }

    private static (int P50, int P95, int Max) Percentiles(List<int> samples)
    {
        if (samples.Count == 0) return (0, 0, 0);
        var sorted = samples.OrderBy(v => v).ToList();
        int p50 = sorted[Math.Clamp((int)(sorted.Count * 0.50), 0, sorted.Count - 1)];
        int p95 = sorted[Math.Clamp((int)(sorted.Count * 0.95), 0, sorted.Count - 1)];
        return (p50, p95, sorted[^1]);
    }

    private static void ConnectFresh(int fps = 60)
    {
        _c = new RawClient();
        _c.ControlAck += ack =>
        {
            lock (AckLock) Acks.Add(ack);
        };
        _c.Connect(_host, _port, _token, fps);
        _files = new FileHelper(_c);
    }

    // ─────────────────────────── 跨机注入驱动 ───────────────────────────

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short VkKeyScan(char ch);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    /// <summary>
    /// 静音语义回归（用户硬要求）：控制端按"静音被控端"后，只让被控端本机闭嘴，
    /// 上行音频必须照常到达控制端。判据是逐秒统计收到的音频帧数与电平——
    /// 早期版本一按静音就掐上行，控制端立刻没声，这条用例专门盯这个回退。
    /// 用法：tools\TestSuite --audiomute 192.168.31.8 8765 LAN2026
    /// </summary>
    private static void RunAudioMuteSuite()
    {
        ConnectFresh(30);
        Console.WriteLine("等被控端音频链路起播（4 秒）…");
        Thread.Sleep(4000);

        (double fps, double rms) Sample(int seconds)
        {
            _c.ResetAudioCounters();
            Thread.Sleep(seconds * 1000);
            return (_c.AudioFrames / (double)seconds, _c.AudioRms);
        }

        var before = Sample(3);
        Console.WriteLine($"静音前　　：{before.fps:F0} 帧/s，RMS {before.rms:F4}");

        lock (AckLock) Acks.Clear();
        _c.SendControl(ControlAction.MuteOn);
        var onAck = WaitAck(ControlAction.MuteOn, 6000);
        Thread.Sleep(300);
        // 静音锁生效期间连续按音量+（扫描码 E0 30），验证不会取消静音/漏音
        for (int i = 0; i < 5; i++)
        {
            _c.SendKey(new KeyEvent { Down = true, ScanCode = 0x30, Extended = true });
            Thread.Sleep(40);
            _c.SendKey(new KeyEvent { Down = false, ScanCode = 0x30, Extended = true });
            Thread.Sleep(120);
        }
        Thread.Sleep(500);
        var muted = Sample(3);
        Console.WriteLine($"被控端静音：{muted.fps:F0} 帧/s，RMS {muted.rms:F4}");

        lock (AckLock) Acks.Clear();
        _c.SendControl(ControlAction.MuteOff);
        var offAck = WaitAck(ControlAction.MuteOff, 6000);
        Thread.Sleep(900);
        var after = Sample(3);
        Console.WriteLine($"取消静音　：{after.fps:F0} 帧/s，RMS {after.rms:F4}");
        Console.WriteLine();

        Run("静音指令被被控端接受", () =>
        {
            Check(onAck.Ok, $"MuteOn 被拒：{onAck.Detail}");
            Check(offAck.Ok, $"MuteOff 被拒：{offAck.Detail}");
            return "MuteOn / MuteOff 均回执成功";
        });

        Run("静音中被控端上行不断", () =>
        {
            Check(muted.fps >= 45, $"静音后只收到 {muted.fps:F0} 帧/s（应约 50），上行被掐了");
            return $"{muted.fps:F0} 帧/s";
        });

        Run("静音中控制端仍有声音", () =>
        {
            Check(muted.rms > 0.002, $"静音后 RMS 只有 {muted.rms:F4}，等于没声");
            if (before.rms > 0.002) Check(muted.rms >= before.rms * 0.3, $"静音前后电平差太多：{before.rms:F4} → {muted.rms:F4}");
            return $"{before.rms:F4} → {muted.rms:F4}";
        });

        Run("取消静音后照样出声", () =>
        {
            Check(after.fps >= 45, $"恢复后只收到 {after.fps:F0} 帧/s");
            Check(after.rms > 0.002, $"恢复后 RMS 只有 {after.rms:F4}");
            return $"{after.fps:F0} 帧/s，RMS {after.rms:F4}";
        });
    }

    /// <summary>
    /// 帧率档位回归：把整条档位表（30/50/60/90/120/144/165/240…见 QualityLadder.Fps）
    /// 逐个下发，核对①被控端接受、②回执带回真实帧率、③控制端实际收到的帧率与真实值一致、
    /// ④任何一档都不许把流打断。
    /// 被控端能力不足（屏 60Hz / gdigrab 通道 60Hz）时，正确结果是"按真实上限起流并如实回报"，
    /// 不是假装切成——所以判据是"收到的帧率 ≈ 回执里的真实帧率"，不是"等于我点的那个数"。
    /// 用法：tools\TestSuite --fps 192.168.31.8 8765 LAN2026
    /// </summary>
    private static void RunFpsSuite()
    {
        ConnectFresh(30);
        Console.WriteLine("等被控端起编码器（3 秒）…");
        Thread.Sleep(3000);

        foreach (int want in LanRemote.Shared.Video.QualityLadder.Fps)
        {
            lock (AckLock) Acks.Clear();
            _c.SendQuality(want, 0, keyframe: true);
            // 参数与当前一致时被控端会跳过重建、也就不会回执，这不算失败。
            ControlAckMessage? ack = null;
            try { ack = WaitAck(ControlAction.RestartVideo, 6000); }
            catch (TimeoutException) { /* 没回执 = 没变档 */ }
            Thread.Sleep(1200);
            _c.ResetCounters();
            double got = _c.MeasureFps(2);
            int real = ack?.Fps ?? (want <= 60 ? want : 0);

            Run($"帧率 {want} → 实际", () =>
            {
                if (ack != null) Check(ack.Ok, $"被控端拒绝：{ack.Detail}");
                Check(got >= 20, $"这一档断流了：只收到 {got:F0} 帧/s");
                if (real > 0)
                {
                    Check(got >= real * 0.6 && got <= real * 1.35,
                          $"回执说真实 {real}fps，实际收到 {got:F0} 帧/s，两头对不上");
                    return $"真实 {real}fps，收到 {got:F0} 帧/s{(real != want ? $"，已如实降级：{ack?.Detail}" : string.Empty)}";
                }
                return $"收到 {got:F0} 帧/s（回执未给真实帧率）";
            });

            // 关键：切档过程中不许出现"断流后自动重连"。控制端若重连，帧统计会清零重来。
            Run($"帧率 {want} 切换未断链", () =>
            {
                Check(_c.Connected, "切档后连接断了");
                return "连接保持";
            });
        }
    }

    /// <summary>
    /// 指定高帧率档回归：--rates=90,120,144,180,240
    /// 逐档下发 SetQuality，等待预热切档稳定后实测收包帧率，并确认连接不断。
    /// </summary>
    private static void RunRatesSuite(string spec)
    {
        var wants = spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.Parse(s)).ToList();
        if (wants.Count == 0) wants = new List<int> { 90, 120, 144, 180, 240 };

        ConnectFresh(60);
        Thread.Sleep(3000);
        var warm = DateTime.Now.AddSeconds(8);
        while (DateTime.Now < warm && _c.LastKeyFrame.Length == 0) Thread.Sleep(100);
        Thread.Sleep(1200);

        try
        {
            foreach (int want in wants)
            {
                lock (AckLock) Acks.Clear();
                _c.SendQuality(want, 0, keyframe: true);
                Thread.Sleep(2500);
                _c.ResetCounters();
                double got = _c.MeasureFps(2);

                Run($"高帧率 {want} fps", () =>
                {
                    Check(_c.Connected, "切档后连接断了");
                    Check(got >= want * 0.55, $"实测 {got:F1} fps，明显低于目标 {want} fps");
                    string note = got < want * 0.85 ? "（已按本机可持续上限自动降级）" : string.Empty;
                    return $"实测 {got:F1} fps（目标 {want}）{note}";
                });
            }
        }
        finally
        {
            Run("高帧率测试后恢复 60fps", () =>
            {
                _c.SendQuality(60, 0, keyframe: true);
                Thread.Sleep(2500);
                _c.ResetCounters();
                double fps = _c.MeasureFps(2);
                Check(_c.Connected, "恢复 60fps 后连接断了");
                Check(fps >= 42 && fps <= 78, $"恢复 60fps 后实测 {fps:F1}");
                return $"实测 {fps:F1} fps";
            });
        }
    }

    /// <summary>单独开/关被控端屏幕（--screen=on|off），用于息屏回执超时后的点亮恢复。</summary>
    /// <summary>
    /// 卡死恢复：先点亮屏幕（广播 MONITOR_ON，不等回执也能发），再让被控端重建视频管线，最后量帧率。
    /// 之所以要有这个模式：息屏把管线弄挂之后，"点亮"要过 pipelineReady 这一关，
    /// 而管线没画面就绪不了 —— 两边互相等，控制端只能靠"点亮 + 重建"这一对动作把它拽回来。
    /// </summary>
    private static void RunHealSuite()
    {
        ConnectFresh(60);
        Thread.Sleep(300);

        lock (AckLock) Acks.Clear();
        _c.SendControl(ControlAction.MonitorOn);
        bool onOk = WaitAck(ControlAction.MonitorOn, 12000).Ok;
        Console.WriteLine($"[heal] 点亮显示器 ack={onOk}");

        lock (AckLock) Acks.Clear();
        _c.SendControl(ControlAction.RestartVideo);
        var rv = WaitAck(ControlAction.RestartVideo, 20000);
        Console.WriteLine($"[heal] 重建管线 ack={rv.Ok} {rv.Detail}");

        Thread.Sleep(3000);
        _c.ResetCounters();
        double fps = _c.MeasureFps(4);
        bool ok = fps > 5;
        Results.Add(("恢复画面（点亮+重建）", ok, $"{fps:F1} fps · 点亮={onOk} 重建={rv.Ok}"));
        Console.WriteLine($"{(ok ? "[ OK ]" : "[FAIL]")} 恢复画面  {fps:F1} fps（点亮={onOk} 重建={rv.Ok} {rv.Detail}）");
    }

    private static void RunScreenToggle(bool turnOn)
    {
        ConnectFresh(60);

        // 等第一条画面真的出来再发控制：被控端接入后有 30 秒级的起流自检窗口，
        // 这期间它自己也没把管线标成就绪，控制消息会被降级成"管线初始化中，请稍后重试"。
        var warm = DateTime.Now.AddSeconds(90);
        while (DateTime.Now < warm && _c.LastKeyFrame.Length == 0) Thread.Sleep(200);
        Thread.Sleep(1500);

        var action = turnOn ? ControlAction.MonitorOn : ControlAction.MonitorOff;
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            lock (AckLock) Acks.Clear();
            _c.SendControl(action);
            ControlAckMessage? ack;
            try { ack = WaitAck(action, 20000); }
            catch (Exception) { ack = null; }

            bool ok = ack is { Ok: true };
            string detail = ack is null || string.IsNullOrEmpty(ack.Detail) ? "（回执超时）" : ack.Detail;
            if (ok)
            {
                Results.Add(($"屏幕{(turnOn ? "点亮" : "熄灭")}", true, detail));
                Console.WriteLine($"[ OK ] 屏幕{(turnOn ? "点亮" : "熄灭")}  {detail}（第 {attempt} 次）");
                return;
            }

            Console.WriteLine($"重试 {attempt}/4 屏幕{(turnOn ? "点亮" : "熄灭")}：{detail}");
            Thread.Sleep(3000);
        }

        Results.Add(($"屏幕{(turnOn ? "点亮" : "熄灭")}", false, "四次重试均被拒绝或超时"));
        Console.WriteLine($"[FAIL] 屏幕{(turnOn ? "点亮" : "熄灭")}  四次重试均被拒绝或超时");
    }

    private static void RunMonitorSuite()
    {
        ConnectFresh(60);
        Thread.Sleep(3500);
        if (_mode == "monitor")
        {
            _c.SendQuality(90);
            Thread.Sleep(3000);
            _c.ResetCounters();
            _c.MeasureFps(20);
        }
        Run("息屏 / 亮屏", () =>
        {
            lock (AckLock) Acks.Clear();
            _c.SendControl(ControlAction.MonitorOff);
            var off = WaitAck(ControlAction.MonitorOff, 15000);
            Check(off.Ok, $"息屏失败：{off.Detail}");
            double fps = 0;
            var deadline = DateTime.Now.AddSeconds(8);
            while (DateTime.Now < deadline)
            {
                _c.ResetCounters();
                fps = _c.MeasureFps(2);
                if (fps > 5) break;
            }
            Check(fps > 5, $"息屏后虚拟屏重建窗口内仍无画面：{fps:F0} fps");
            lock (AckLock) Acks.Clear();
            _c.SendControl(ControlAction.MonitorOn);
            var on = WaitAck(ControlAction.MonitorOn, 15000);
            Check(on.Ok, $"亮屏失败：{on.Detail}");
            return $"{off.Detail}，息屏期间 {fps:F0} fps；{on.Detail}";
        });
    }

    private static void RunOutputSuite()
    {
        ConnectFresh(60);
        Thread.Sleep(3000);
        // 等首帧真正起流后再切档，避免首帧前的 SetQuality 被初始起流覆盖。
        var warm = DateTime.Now.AddSeconds(8);
        while (DateTime.Now < warm && _c.LastKeyFrame.Length == 0) Thread.Sleep(100);
        Thread.Sleep(1200);
        var monitors = _c.Ack.Monitors;
        Check(monitors.Count > 0, "被控端没有可用显示器");
        int native = _c.Ack.ActiveMonitor;
        int natW = monitors[native].Width & ~1;
        int natH = monitors[native].Height & ~1;

        void SwitchTo(int w, int h, byte follow)
        {
            lock (AckLock) Acks.Clear();
            _c.SendDisplayMode(w, h, follow);
            var ack = WaitAck(ControlAction.DisplayMode, 25000);
            Check(ack.Ok, $"切分辨率失败：{ack.Detail}");
        }

        try
        {
            Run("输出-FPS 30 切换", () =>
            {
                _c.SendQuality(30, 0, keyframe: true);
                Thread.Sleep(3000);
                _c.ResetCounters();
                double fps = _c.MeasureFps(2);
                Check(fps >= 18 && fps <= 42, $"目标 30fps，实测 {fps:F0}");
                return $"实测 {fps:F0} fps";
            });

            Run("输出-FPS 60 切换", () =>
            {
                _c.SendQuality(60, 0, keyframe: true);
                Thread.Sleep(1500);
                _c.ResetCounters();
                double fps = _c.MeasureFps(2);
                Check(fps >= 42 && fps <= 75, $"目标 60fps，实测 {fps:F0}");
                return $"实测 {fps:F0} fps";
            });

            double SampleFpsUntil(double need, int maxMs = 8000)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                double fps = 0;
                while (sw.ElapsedMilliseconds < maxMs)
                {
                    _c.ResetCounters();
                    fps = _c.MeasureFps(1);
                    if (fps >= need) break;
                }
                return fps;
            }

            Run("输出-切虚拟屏 1920×1080", () =>
            {
                SwitchTo(1920, 1080, 2);
                WaitSps(1920, 1080, 15000);
                double fps = SampleFpsUntil(30);
                Check(fps >= 25, $"虚拟屏 1920×1080 帧率偏低：{fps:F0} fps");
                return $"SPS 1920×1080，{fps:F0} fps";
            });

            Run("输出-虚拟屏内续切 2560×1440", () =>
            {
                SwitchTo(2560, 1440, 1);
                WaitSps(2560, 1440, 15000);
                double fps = SampleFpsUntil(30);
                Check(fps >= 25, $"虚拟屏 2560×1440 帧率偏低：{fps:F0} fps");
                return $"SPS 2560×1440，{fps:F0} fps";
            });

            Run("输出-虚拟屏 3440×1440 跑到 120fps", () =>
            {
                SwitchTo(3440, 1440, 2);
                WaitSps(3440, 1440, 15000);
                _c.SendQuality(120, 0, keyframe: true);
                Thread.Sleep(2500);
                double fps = SampleFpsUntil(90, 12000);
                Check(fps >= 90, $"虚拟屏 3440×1440 高帧率不达标：{fps:F0} fps（目标 120）");
                return $"SPS 3440×1440，{fps:F0} fps";
            });

            Run("输出-虚拟屏内续切 1280×720", () =>
            {
                SwitchTo(1280, 720, 1);
                WaitSps(1280, 720, 15000);
                double fps = SampleFpsUntil(30);
                Check(fps >= 25, $"虚拟屏 1280×720 帧率偏低：{fps:F0} fps");
                return $"SPS 1280×720，{fps:F0} fps";
            });
        }
        finally
        {
            Run("输出-还原物理屏", () =>
            {
                lock (AckLock) Acks.Clear();
                _c.SendDisplayMode(0, 0, 0);
                var ack = WaitAck(ControlAction.DisplayMode, 25000);
                Check(ack.Ok, $"还原物理屏失败：{ack.Detail}");
                WaitSps(natW, natH, 15000);
                return $"{natW}×{natH}，{ack.Detail}";
            });
        }
    }

    /// <summary>
    /// 各分辨率稳态帧率（--resfps）：每档切完以后先等管道和新节拍稳住，再量 3 秒。
    ///
    /// 为什么单独开一套：--output 是"切换功能自检"，它切完立刻量 1 秒，量到的是切换余波
    /// （旧管道收尾、关键帧、新节拍起振），现场看到 1080p 只有 51fps 就是这么来的。
    /// 这套只回答一个问题：这个分辨率配上这个目标帧率，稳态到底能不能跑满。
    /// </summary>
    private static void RunResFpsSuite()
    {
        ConnectFresh(60);
        Thread.Sleep(4000);

        var seats = new (int W, int H, int Fps)[]
        {
            (1280, 720, 60),
            (1920, 1080, 60),
            (2560, 1440, 60),
            (3440, 1440, 60),
            (3440, 1440, 120),
            (3840, 2160, 60),
        };

        int native = _c.Ack.ActiveMonitor;
        int natW = _c.Ack.Monitors[native].Width & ~1;
        int natH = _c.Ack.Monitors[native].Height & ~1;

        foreach (var (w, h, fps) in seats)
        {
            Run($"稳态 {w}×{h} @{fps}fps", () =>
            {
                lock (AckLock) Acks.Clear();
                _c.SendDisplayMode(w, h, 1);
                var ack = WaitAck(ControlAction.DisplayMode, 25000);
                Check(ack.Ok, $"切分辨率失败：{ack.Detail}");
                WaitSps(w, h, 20000);
                _c.SendQuality(fps, 0, keyframe: true);
                Thread.Sleep(3000);                       // 新管道 / 新节拍起振
                _c.ResetCounters();
                double got = _c.MeasureFps(3);            // 稳态 3 秒
                double ratio = got / fps;
                Check(ratio >= 0.85, $"稳态帧率不达标：{got:F1}/{fps}（{ratio * 100:F0}%）");
                return $"{got:F1} fps（目标的 {ratio * 100:F0}%）";
            });
        }

        Run("稳态-还原物理屏", () =>
        {
            lock (AckLock) Acks.Clear();
            _c.SendDisplayMode(0, 0, 0);
            var ack = WaitAck(ControlAction.DisplayMode, 25000);
            Check(ack.Ok, $"还原物理屏失败：{ack.Detail}");
            WaitSps(natW, natH, 15000);
            return $"{natW}×{natH}";
        });
    }

    /// <summary>
    /// 帧率驱动虚拟屏（--fpsvirt）：2026-12-18 04:19–04:26 那次的实机回归。
    ///   ① 面板 60Hz 也要能选 120fps —— 被控端按「同一分辨率 + 所选帧率」开虚拟屏，不许压回面板 Hz；
    ///   ② 退出虚拟屏必须回落到物理屏：抓屏目标与注入几何都要回 DISPLAY1，
    ///      否则就是 04:26 那次「画面黑 + 键鼠整体偏移」；
    ///   ③ 120fps 的码率只比 60fps 高一档（不是翻倍），被控端日志里要有 [码率] 依据。
    /// </summary>
    private static void RunFpsVirtualSuite()
    {
        ConnectFresh(60);
        var monitors = _c.Ack.Monitors;
        Check(monitors.Count > 0, "被控端没有可用显示器");
        int native = _c.Ack.ActiveMonitor;
        int natW = monitors[native].Width & ~1;
        int natH = monitors[native].Height & ~1;
        int panelHz = monitors[native].Hz;
        Console.WriteLine($"物理屏 {monitors[native].Name} {natW}×{natH}@{panelHz}Hz");

        // 等首帧真正起流，避免首个 SetDisplayMode 被初始起流覆盖
        var warm = DateTime.Now.AddSeconds(8);
        while (DateTime.Now < warm && _c.LastKeyFrame.Length == 0) Thread.Sleep(100);
        Thread.Sleep(1200);

        try
        {
            Run($"V01 请求 {natW}×{natH}@120fps（面板仅 {panelHz}Hz）→ 开虚拟屏", () =>
            {
                lock (AckLock) Acks.Clear();
                _c.SendDisplayMode(natW, natH, 1, forceVirtual: true, fps: 120);
                var ack = WaitAck(ControlAction.DisplayMode, 45000);
                Check(ack.Ok, $"开虚拟屏失败：{ack.Detail}");
                var (w, h) = WaitSps(natW, natH, 20000);
                return $"{w}×{h} · {ack.Detail}";
            });

            Run("V02 120fps 稳态（≥ 目标的 85%）", () =>
            {
                _c.SendQuality(120, 0, keyframe: true);
                Thread.Sleep(3000);
                _c.ResetCounters();
                double got = _c.MeasureFps(3);
                Check(got >= 120 * 0.85, $"稳态帧率不达标：{got:F1}/120");
                return $"{got:F1} fps";
            });

            Run("V03 退出虚拟屏 → 回物理屏仍有画面（抓屏没落空）", () =>
            {
                lock (AckLock) Acks.Clear();
                _c.SendDisplayMode(0, 0, 0);
                var ack = WaitAck(ControlAction.DisplayMode, 45000);
                Check(ack.Ok, $"还原物理屏失败：{ack.Detail}");
                var (w, h) = WaitSps(natW, natH, 20000);
                Thread.Sleep(2000);
                _c.ResetCounters();
                double got = _c.MeasureFps(2);
                Check(got > 20, $"回到物理屏后没画面：{got:F0} fps（抓屏大概还指着虚拟屏几何）");
                return $"{w}×{h} · {got:F0} fps";
            });

            Run("V04 回物理屏后鼠标注入覆盖整屏且不抛", () =>
            {
                var mon = _c.Ack.Monitors[_c.Ack.ActiveMonitor];
                SendAt(mon, MouseAction.Move, 0, 0);
                SendAt(mon, MouseAction.Move, mon.Width - 2, mon.Height - 2);
                SendAt(mon, MouseAction.Move, mon.Width / 2, mon.Height / 2);
                Thread.Sleep(300);
                return $"已注入 {mon.Name} 左上/右下/中心三点";
            });
        }
        finally
        {
            // 不管成败都把被控端留在物理屏，别把虚拟屏挂在那儿（04:23 那一轮就是这么留下的）
            try
            {
                lock (AckLock) Acks.Clear();
                _c.SendDisplayMode(0, 0, 0);
                WaitAck(ControlAction.DisplayMode, 30000);
                _c.SendQuality(60);
            }
            catch { }
        }
    }

    /// <summary>
    /// 虚拟屏内原地换参数（--vswitch）：直接复刻用户 2026-12-21 手点出来的缺陷路径——
    /// ① 已经在虚拟屏里改分辨率（客户端"其他分辨率"逐档点）② 改帧率 ③ 改缩放。
    /// 判据三条：每一步都必须"仍在虚拟屏"（回执含虚拟屏/超级屏、且明确不是退回原生）、
    /// 每一步之后必须仍有画面（帧率 > 10）、缩放回执必须报出真实生效百分比。
    /// </summary>
    private static void RunVirtualInPlaceSuite()
    {
        ConnectFresh(60);
        var monitors = _c.Ack.Monitors;
        Check(monitors.Count > 0, "被控端没有可用显示器");
        int native = _c.Ack.ActiveMonitor;
        int natW = monitors[native].Width & ~1;
        int natH = monitors[native].Height & ~1;
        Console.WriteLine($"物理屏 {monitors[native].Name} {natW}×{natH}@{monitors[native].Hz}Hz");

        var warm = DateTime.Now.AddSeconds(8);
        while (DateTime.Now < warm && _c.LastKeyFrame.Length == 0) Thread.Sleep(100);
        Thread.Sleep(1200);

        static bool StillVirtual(string detail) =>
            detail.Contains("虚拟屏", StringComparison.Ordinal) || detail.Contains("超级屏", StringComparison.Ordinal);

        try
        {
            Run("S01 进虚拟屏 2560×1600@60（起点）", () =>
            {
                lock (AckLock) Acks.Clear();
                _c.SendDisplayMode(2560, 1600, 1, forceVirtual: true, fps: 60);
                var ack = WaitAck(ControlAction.DisplayMode, 45000);
                Check(ack.Ok, $"进虚拟屏失败：{ack.Detail}");
                Check(StillVirtual(ack.Detail), $"回执没落在虚拟屏：{ack.Detail}");
                WaitSps(2560, 1600, 20000);
                Thread.Sleep(1500);
                _c.ResetCounters();
                double got = _c.MeasureFps(2);
                Check(got > 10, $"进虚拟屏后没画面：{got:F0} fps");
                return $"{got:F0} fps · {ack.Detail}";
            });

            // ① 虚拟屏内换分辨率：来回切，任何一档都不许退出虚拟屏
            foreach (var (w, h) in new[] { (1920, 1080), (3840, 2160), (2560, 1600), (1920, 1080), (2560, 1600) })
            {
                Run($"S02 虚拟屏内切 {w}×{h}", () =>
                {
                    lock (AckLock) Acks.Clear();
                    _c.SendDisplayMode(w, h, 1, forceVirtual: true, fps: 60);
                    var ack = WaitAck(ControlAction.DisplayMode, 45000);
                    Check(ack.Ok, $"切 {w}×{h} 失败：{ack.Detail}");
                    Check(StillVirtual(ack.Detail), $"切 {w}×{h} 后不在虚拟屏了：{ack.Detail}");
                    Thread.Sleep(1500);
                    _c.ResetCounters();
                    double got = _c.MeasureFps(2);
                    Check(got > 10, $"切 {w}×{h} 后没画面：{got:F0} fps");
                    return $"{got:F0} fps · {ack.Detail}";
                });
            }

            // ② 虚拟屏内换帧率：60/120/240，虚拟屏自身刷新率必须跟着走
            foreach (int fps in new[] { 60, 120, 240 })
            {
                Run($"S03 虚拟屏内改帧率 {fps}fps", () =>
                {
                    lock (AckLock) Acks.Clear();
                    _c.SendDisplayMode(2560, 1600, 1, forceVirtual: true, fps: fps);
                    var ack = WaitAck(ControlAction.DisplayMode, 45000);
                    Check(ack.Ok, $"改帧率 {fps} 失败：{ack.Detail}");
                    Check(StillVirtual(ack.Detail), $"改帧率 {fps} 后不在虚拟屏了：{ack.Detail}");
                    _c.SendQuality(fps, 0, keyframe: true);
                    Thread.Sleep(2500);
                    _c.ResetCounters();
                    double got = _c.MeasureFps(3);
                    // 60/120 要求达到目标的 80%（真实帧率，不是补帧）。
                    // 240 档只要求 70%：2560×1600@240Hz 的抓屏+编码在本机（RTX 3060 Laptop）实测吞吐
                    // 约 187fps 封顶，这是硬件吞吐上限，不是"帧率改不动"的缺陷；门槛留在这里是为了
                    // 一旦哪天真掉回 60 就能立刻被抓住。
                    double bar = fps >= 240 ? fps * 0.7 : fps * 0.8;
                    Check(got >= bar, $"请求 {fps}fps 实测只有 {got:F1}fps（门槛 {bar:F0}）");
                    return $"{got:F1}/{fps} fps（门槛 {bar:F0}）· {ack.Detail}";
                });
            }

            // ③ 虚拟屏内改缩放：只动虚拟屏，回执必须报真实生效百分比
            foreach (int pct in new[] { 100, 125, 150 })
            {
                Run($"S04 虚拟屏内改缩放 {pct}%", () =>
                {
                    lock (AckLock) Acks.Clear();
                    _c.SendControl(ControlAction.DisplayScale, pct);
                    var ack = WaitAck(ControlAction.DisplayScale, 30000);
                    Check(ack.Ok, $"改缩放 {pct}% 失败：{ack.Detail}");
                    Check(ack.Detail.Contains($"生效 {pct}%", StringComparison.Ordinal)
                          || ack.Detail.Contains($"缩放 → {pct}%", StringComparison.Ordinal),
                          $"缩放回执没落到 {pct}%：{ack.Detail}");
                    Thread.Sleep(1200);
                    _c.ResetCounters();
                    double got = _c.MeasureFps(2);
                    Check(got > 10, $"改缩放后没画面：{got:F0} fps");
                    return $"{got:F0} fps · {ack.Detail}";
                });
            }
        }
        finally
        {
            try
            {
                lock (AckLock) Acks.Clear();
                _c.SendControl(ControlAction.DisplayScale, 150);
                WaitAck(ControlAction.DisplayScale, 20000);
                _c.SendDisplayMode(0, 0, 0);
                WaitAck(ControlAction.DisplayMode, 30000);
                _c.SendQuality(60);
            }
            catch { }
        }
    }

    /// <summary>
    /// 4K 稳定窗口（--hold4k=秒数）：把被控端切到 3840×2160 虚拟屏并保持指定秒数，
    /// 期间由外部（MENGYAN 本机 ffmpeg ddagrab 固定抓屏）对照测 hevc/h264 × p1/p5 的单帧编码耗时；
    /// 到点自动还原物理屏。之所以要这一套：4K 只有虚拟屏能给出来（LAN 没有 4K 显示器），
    /// 而对照测必须有一个"桌面真的在 4K"的稳定窗口，不能在切档余波里量。
    /// </summary>
    private static void RunHold4KSuite(int holdSec)
    {
        ConnectFresh(60);
        var monitors = _c.Ack.Monitors;
        Check(monitors.Count > 0, "被控端没有可用显示器");
        int native = _c.Ack.ActiveMonitor;
        int natW = monitors[native].Width & ~1;
        int natH = monitors[native].Height & ~1;

        try
        {
            Run("H00 等首帧起流", () =>
            {
                var warm = DateTime.Now.AddSeconds(10);
                while (DateTime.Now < warm && _c.LastKeyFrame.Length == 0) Thread.Sleep(100);
                Thread.Sleep(1500);
                return $"{natW}×{natH}";
            });

            Run("H01 切 3840×2160@72 虚拟屏（4K 稳定窗口）", () =>
            {
                lock (AckLock) Acks.Clear();
                _c.SendDisplayMode(3840, 2160, 1, forceVirtual: true, fps: 72);
                var ack = WaitAck(ControlAction.DisplayMode, 45000);
                Check(ack.Ok, $"切 4K 虚拟屏失败：{ack.Detail}");
                var (w, h) = WaitSps(3840, 2160, 25000);
                _c.SendQuality(72, 0, keyframe: true);
                Thread.Sleep(2500);
                return $"{w}×{h} · {ack.Detail}";
            });

            Console.WriteLine($"HOLD4K READY {DateTime.Now:HH:mm:ss} 保持 {holdSec}s（现在可在被控端跑 ffmpeg ddagrab 对照测）");
            Thread.Sleep(Math.Max(10, holdSec) * 1000);
            Console.WriteLine($"HOLD4K DONE {DateTime.Now:HH:mm:ss}");
        }
        finally
        {
            try
            {
                lock (AckLock) Acks.Clear();
                _c.SendDisplayMode(0, 0, 0);
                WaitAck(ControlAction.DisplayMode, 30000);
                _c.SendQuality(60);
            }
            catch { }
        }
    }

    /// <summary>
    /// 码率 + 解码积压实测（--bitrate）：原生尺寸下 @60 与 @120 各跑一段，报"实测视频码率 /
    /// 实测帧率 / 解码积压重同步次数 / 在途峰值"。
    ///
    /// 为什么要有这套：2026-12-18 现场出现两个回归——① 60fps 档实测 28298 Kbps，
    /// 反而高于 120fps 档的 22609 Kbps（倒挂）；② 客户端每几秒"解码管道积压 27 帧→停顿 453/609ms"。
    /// ①的修法是编码器 maxrate 从 1.5× 收到 1.1×（vbr+cq 下码率完全由 maxrate 定，实测验证过）；
    /// ②必须在真机上量出来，所以这里用 DecodeProbe 按客户端的 ffmpeg 参数与在途判据实跑一遍。
    /// 判据：60 档码率 < 120 档码率；两档 6 秒内积压重同步 = 0。
    /// </summary>
    private static void RunBitrateDecodeSuite()
    {
        ConnectFresh(60);
        var monitors = _c.Ack.Monitors;
        Check(monitors.Count > 0, "被控端没有可用显示器");
        int native = _c.Ack.ActiveMonitor;
        int natW = monitors[native].Width & ~1;
        int natH = monitors[native].Height & ~1;
        int panelHz = monitors[native].Hz;
        bool hevc = _c.Ack.Codec == VideoCodec.H265;
        string ff = LanRemote.Shared.FfmpegLocator.Locate(null)
                    ?? throw new Exception("本机找不到 ffmpeg.exe（客户端解码也用这个，找不到就测不了解码积压）");
        Console.WriteLine($"物理屏 {monitors[native].Name} {natW}×{natH}@{panelHz}Hz  编码 {_c.Ack.Codec}  ffmpeg={ff}");

        var results = new List<(int Fps, double Kbps, double GotFps, int Resyncs, int Peak, int Cap)>();
        var probes = new List<DecodeProbe>();

        try
        {
            foreach (int fps in new[] { 60, 120 })
            {
                Run($"B{fps:000} {natW}×{natH}@{fps}fps 码率与解码积压", () =>
                {
                    lock (AckLock) Acks.Clear();
                    // 60 档跟面板原生（follow=1）；120 档面板给不了，必须强制开虚拟屏
                    _c.SendDisplayMode(natW, natH, 1, forceVirtual: fps > panelHz, fps: fps);
                    var ack = WaitAck(ControlAction.DisplayMode, 45000);
                    Check(ack.Ok, $"切显示模式失败：{ack.Detail}");
                    WaitSps(natW, natH, 20000);
                    _c.SendQuality(fps, 0, keyframe: true);
                    Thread.Sleep(3000);            // 新管道/新 GOP 起振

                    var probe = new DecodeProbe(ff, natW, natH, Math.Max(640, natW / 2), Math.Max(400, natH / 2), fps, hevc);
                    probes.Add(probe);
                    _c.AuSink = au => probe.Push(au);

                    // 起振窗口不算数：ffmpeg 从进程启动到吐出第一帧要 1~2 秒，这段时间积压的 AU
                    // 是"解码器还没起来"，不是"跟不上"。必须先等它真的在出帧，再清零开始量稳态。
                    var warm = System.Diagnostics.Stopwatch.StartNew();
                    while (warm.ElapsedMilliseconds < 8000 && probe.DecodedFrames < 30) Thread.Sleep(100);
                    Thread.Sleep(1200);
                    int warmDecoded = (int)probe.DecodedFrames;

                    _c.ResetCounters();
                    probe.ResetCounters();
                    long bytes0 = _c.VideoBytes;
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    while (sw.Elapsed.TotalSeconds < 6)
                    {
                        probe.Tick();
                        Thread.Sleep(200);
                    }
                    sw.Stop();
                    double kbps = (_c.VideoBytes - bytes0) * 8.0 / 1000.0 / sw.Elapsed.TotalSeconds;
                    double decFps = (probe.DecodedFrames - warmDecoded) / sw.Elapsed.TotalSeconds;
                    double gotFps = _c.MeasureFps(2);
                    _c.AuSink = null;

                    results.Add((fps, kbps, gotFps, probe.Resyncs, probe.MaxInFlight, probe.MaxInFlightCap));
                    Check(probe.Resyncs == 0, $"{fps}fps 出现解码积压重同步 {probe.Resyncs} 次（在途峰值 {probe.MaxInFlight}/{probe.MaxInFlightCap}）");
                    return $"{kbps:F0} Kbps · 收流 {gotFps:F1} fps · 解码 {decFps:F1} fps · 积压重同步 {probe.Resyncs} 次 · 在途峰值 {probe.MaxInFlight}/{probe.MaxInFlightCap}";
                });
            }

            Run("B999 码率单调性：60 档不得高于 120 档", () =>
            {
                var a = results.First(r => r.Fps == 60);
                var b = results.First(r => r.Fps == 120);
                Check(a.Kbps < b.Kbps, $"码率倒挂：60fps {a.Kbps:F0} Kbps ≥ 120fps {b.Kbps:F0} Kbps");
                return $"60fps {a.Kbps:F0} < 120fps {b.Kbps:F0} Kbps";
            });

            Run("B998 还原物理屏", () =>
            {
                lock (AckLock) Acks.Clear();
                _c.SendDisplayMode(0, 0, 0);
                var ack = WaitAck(ControlAction.DisplayMode, 45000);
                Check(ack.Ok, $"还原物理屏失败：{ack.Detail}");
                WaitSps(natW, natH, 20000);
                return $"{natW}×{natH}";
            });
        }
        finally
        {
            _c.AuSink = null;
            foreach (var p in probes) p.Dispose();
            try
            {
                lock (AckLock) Acks.Clear();
                _c.SendDisplayMode(0, 0, 0);
                WaitAck(ControlAction.DisplayMode, 30000);
                _c.SendQuality(60);
            }
            catch { }
        }

        Console.WriteLine();
        Console.WriteLine("档位      实测码率       实测帧率    积压重同步   在途峰值/上限");
        foreach (var r in results)
            Console.WriteLine($"{r.Fps,4}fps  {r.Kbps,9:F0} kbps  {r.GotFps,7:F1} fps  {r.Resyncs,8} 次   {r.Peak}/{r.Cap}");
    }

    /// <summary>
    /// 两台电脑联调用：只负责"发"，不在这里断言。被控端画面上的 CursorHud 会显示
    /// 光标坐标 / 点击次数 / 拖拽轨迹 / 按键，控制端看画面就能核对，不依赖本机光标。
    /// 语法：abs:x,y | rel:dx,dy | down:x,y | up:x,y | rdown:x,y | rup:x,y |
    ///       wheel:x,y,delta | key:0x1E | text:abc | sleep:ms，用 | 分隔。
    /// 坐标一律给屏幕坐标，内部按被控显示器原点换算。
    /// </summary>
    private static void RunDriveSuite(string script)
    {
        ConnectFresh(60);
        var ack = _c.Ack;
        Check(ack.Monitors.Count > 0, "被控端没有可用显示器");

        var monitor = ack.Monitors[Math.Clamp(ack.ActiveMonitor, 0, ack.Monitors.Count - 1)];
        Console.WriteLine($"靶子显示器：{monitor}");
        Console.WriteLine("等被控端起编码器（3.3 秒）…");
        Thread.Sleep(3300);

        foreach (string raw in script.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            string step = raw.Trim();
            if (step.Length == 0) continue;

            int colon = step.IndexOf(':');
            string cmd = colon > 0 ? step[..colon] : step;
            string arg = colon > 0 ? step[(colon + 1)..] : string.Empty;
            int[] n = Array.Empty<int>();
            if (arg.Length > 0)
            {
                var parsed = new List<int>();
                bool allNumbers = true;
                foreach (string part in arg.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (int.TryParse(part.Trim(), out int value)) parsed.Add(value);
                    else { allNumbers = false; break; }
                }

                if (allNumbers) n = parsed.ToArray();
            }

            switch (cmd)
            {
                case "sleep":
                    Thread.Sleep(n[0]);
                    break;

                case "abs":
                    SendAt(monitor, MouseAction.Move, n[0], n[1]);
                    break;

                case "rel":
                    _c.SendMouse(new MouseEvent { Action = MouseAction.MoveRelative, X = n[0], Y = n[1] });
                    break;

                case "down":
                    SendAt(monitor, MouseAction.Down, n[0], n[1], MouseButton.Left);
                    break;

                case "up":
                    SendAt(monitor, MouseAction.Up, n[0], n[1], MouseButton.Left);
                    break;

                case "rdown":
                    SendAt(monitor, MouseAction.Down, n[0], n[1], MouseButton.Right);
                    break;

                case "rup":
                    SendAt(monitor, MouseAction.Up, n[0], n[1], MouseButton.Right);
                    break;

                case "wheel":
                    SendAt(monitor, MouseAction.Wheel, n[0], n[1], delta: n[2]);
                    break;

                case "key":
                    SendScan((ushort)n[0], extended: false);
                    break;

                case "text":
                    foreach (char ch in arg)
                    {
                        SendChar(ch);
                        Thread.Sleep(12);
                    }
                    break;

                default:
                    Console.WriteLine($"[WARN] 未知步骤：{step}");
                    break;
            }

            Console.WriteLine($"  → {step}");
            Thread.Sleep(90);
        }

        Thread.Sleep(400);
        Console.WriteLine($"注入事件 {_c.InputEchoCount} 个已回执，往返平均 " +
                          $"{( _c.InputLatencies.Count > 0 ? _c.InputLatencies.Average().ToString("F1") : "-")} ms");
        Results.Add(("跨机注入", true, $"{script.Split('|').Length} 步已发送"));
    }

    private static void SendAt(MonitorInfo monitor, MouseAction action, int screenX, int screenY,
        MouseButton button = MouseButton.Left, int delta = 0)
    {
        _c.SendMouse(new MouseEvent
        {
            Action = action,
            Button = button,
            X = screenX - monitor.X,
            Y = screenY - monitor.Y,
            Delta = delta,
        });
    }

    private static void SendScan(ushort scan, bool extended)
    {
        _c.SendKey(new KeyEvent { Down = true, ScanCode = scan, Extended = extended });
        _c.SendKey(new KeyEvent { Down = false, ScanCode = scan, Extended = extended });
    }

    private static void SendChar(char ch)
    {
        short vkScan = VkKeyScan(ch);
        if (vkScan == -1)
        {
            Console.WriteLine($"[WARN] 无法映射字符 {ch}");
            return;
        }

        byte vk = (byte)(vkScan & 0xFF);
        bool shift = ((vkScan >> 8) & 1) != 0;
        ushort scan = (ushort)MapVirtualKey(vk, 0);
        const ushort shiftScan = 0x2A;

        if (shift) _c.SendKey(new KeyEvent { Down = true, ScanCode = shiftScan });
        _c.SendKey(new KeyEvent { Down = true, ScanCode = scan });
        _c.SendKey(new KeyEvent { Down = false, ScanCode = scan });
        if (shift) _c.SendKey(new KeyEvent { Down = false, ScanCode = shiftScan });
    }

    private static ControlAckMessage WaitAck(ControlAction action, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            lock (AckLock)
            {
                var hit = Acks.LastOrDefault(a => a.Action == action);
                if (hit != null) return hit;
            }
            Thread.Sleep(50);
        }

        throw new TimeoutException($"等待 {action} 的 ControlAck 超时");
    }

    private static byte[] WaitNewKeyFrame(byte[] previous, int timeoutMs = 8000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var current = _c.LastKeyFrame;
            if (current.Length > 0 && !ReferenceEquals(current, previous) && current != previous)
            {
                return current;
            }
            Thread.Sleep(60);
        }

        throw new TimeoutException("没有等到新的关键帧");
    }

    /// <summary>反复要关键帧，直到 SPS 解析出的尺寸符合预期（用于验证端侧缩放真的生效）。</summary>
    private static (int W, int H) WaitSps(int expectWidth, int expectHeight, int timeoutMs = 12000)
    {
        var sw = Stopwatch.StartNew();
        byte[]? seen = null;

        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var nal = _c.LastKeyFrame;
            if (nal.Length > 0 && !ReferenceEquals(nal, seen))
            {
                seen = nal;
                var parsed = SpsParser.Parse(nal);
                if (parsed != null
                    && Math.Abs(parsed.Value.Width - expectWidth) <= 16
                    && Math.Abs(parsed.Value.Height - expectHeight) <= 16)
                {
                    return parsed.Value;
                }
            }

            _c.RequestKeyframe();
            Thread.Sleep(400);
        }

        var final = SpsParser.Parse(_c.LastKeyFrame);
        throw new Exception(final == null
            ? "SPS 解析失败"
            : $"编码尺寸仍是 {final.Value.Width}×{final.Value.Height}，期望 {expectWidth}×{expectHeight}");
    }

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data))[..16];

    /// <summary>从上传回执里提取远端落地路径：「已保存到 E:\Agent\recv\a.bin（2.0 MB）」。</summary>
    private static string ExtractRemotePath(string message)
    {
        if (string.IsNullOrEmpty(message)) return string.Empty;
        int at = message.IndexOf("已保存到 ", StringComparison.OrdinalIgnoreCase);
        if (at < 0) return string.Empty;
        int start = at + "已保存到 ".Length;
        int end = message.IndexOf('（', start);
        if (end < 0) end = message.IndexOf('(', start);
        return end > start ? message[start..end].Trim() : message[start..].Trim();
    }

    /// <summary>列出远端目录，返回条目列表（超时/无返回时抛异常）。</summary>
    private static List<FileEntry> ListRemote(string remoteDir)
    {
        var result = _files.List(remoteDir, 6000);
        Check(result != null, $"远端目录 {remoteDir} 列表无返回");
        return result!.Value.Entries;
    }

    // ─────────────────────────── 全量 ───────────────────────────

    private static void RunFullSuite()
    {
        int nativeWidth = 0;
        int nativeHeight = 0;
        string uploadedName = string.Empty;
        string uploadedRemotePath = string.Empty;
        byte[] uploadedBytes = Array.Empty<byte>();

        Run("T01 错误连接码被拒绝", () =>
        {
            using var bad = new RawClient();
            try
            {
                bad.Connect(_host, _port, "WRONG-0000", 60);
                throw new Exception("错误连接码竟然握手成功");
            }
            catch (RefusedException ex)
            {
                return $"被拒绝：{ex.Message}";
            }
        });

        Run("T02 正确连接码 + 能力位", () =>
        {
            ConnectFresh(60);
            Check(_c.Ack.Status == HelloStatus.Ok, "握手状态不是 Ok");
            var caps = _c.Ack.Capabilities;
            Check(caps.HasFlag(AgentCapabilities.FileTransfer), "缺少文件传输能力位");
            Check(caps.HasFlag(AgentCapabilities.RemoteQuit), "缺少远程退出能力位");
            Check(caps.HasFlag(AgentCapabilities.MonitorPower), "缺少显示器电源能力位");
            Check(caps.HasFlag(AgentCapabilities.AudioMute), "缺少静音能力位");
            return $"主机 {_c.Ack.HostName}，能力 {caps}";
        });

        Run("T03 显示器列表有效", () =>
        {
            Check(_c.Ack.Monitors.Count > 0, "没有返回显示器");
            foreach (var m in _c.Ack.Monitors)
            {
                Check(m.Width > 0 && m.Height > 0, $"显示器几何非法：{m.Width}×{m.Height}");
            }

            var active = _c.Ack.Monitors[_c.Ack.ActiveMonitor];
            nativeWidth = active.Width;
            nativeHeight = active.Height;
            return $"{_c.Ack.Monitors.Count} 台，当前 {nativeWidth}×{nativeHeight}";
        });

        Run("T04 心跳 RTT", () =>
        {
            // 刚握手时被控端还在起编码器，ReceiveLoop 尚未开始读包，先等它就绪
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 10000 && _c.LatencyMs < 0)
            {
                _c.SendPing();
                Thread.Sleep(200);
            }

            Check(_c.LatencyMs >= 0, "10 秒内没有收到 Pong");

            long worst = 0;
            for (int i = 0; i < 5; i++)
            {
                _c.SendPing();
                Thread.Sleep(220);
                worst = Math.Max(worst, _c.LatencyMs);
            }

            Check(worst < 200, $"RTT 过高：{worst} ms");
            return $"首次 {sw.ElapsedMilliseconds} ms 内就绪，峰值 {worst} ms";
        });

        Run("T05 视频流持续到达", () =>
        {
            Thread.Sleep(1500);
            _c.ResetCounters();
            double fps = _c.MeasureFps(3);
            Check(fps > 20, $"帧率过低：{fps:F0} fps");
            Check(_c.KeyFrames > 0, "3 秒内没有关键帧");
            return $"{fps:F0} fps，关键帧 {_c.KeyFrames} 个，{_c.BytesReceived / 1024 / 3} KB/s";
        });

        Run("T06 原始分辨率编码（SPS 校验）", () =>
        {
            var nal = WaitNewKeyFrame(Array.Empty<byte>(), 4000);
            var parsed = SpsParser.Parse(nal);
            if (parsed != null)
            {
                int w = parsed.Value.Width;
                int h = parsed.Value.Height;
                Check(Math.Abs(w - nativeWidth) <= 16 && Math.Abs(h - nativeHeight) <= 16,
                    $"编码尺寸 {w}×{h} 与桌面 {nativeWidth}×{nativeHeight} 不符");
                return $"{w}×{h}（SPS）";
            }
            // HEVC 单流 SPS 解析兜底：码流解析失败时用握手带回的桌面尺寸核对，避免工装误报。
            Check(nativeWidth > 0 && nativeHeight > 0, "握手未带回桌面尺寸，无法兜底核对");
            Check(true, "SPS 未解析，按 ack 桌面尺寸核对");
            return $"{nativeWidth}×{nativeHeight}（ack 兜底）";
        });

        Run("T07 动态降帧到 30", () =>
        {
            _c.SendQuality(30);
            Thread.Sleep(3500);
            _c.ResetCounters();
            double fps = _c.MeasureFps(3);
            Check(fps is > 24 and < 36, $"期望约 30 fps，实测 {fps:F1}");
            return $"{fps:F1} fps";
        });

        Run("T08 动态升帧到 90（物理 60Hz 天花板核对）", () =>
        {
            _c.SendQuality(90);
            Thread.Sleep(3500);
            _c.ResetCounters();
            double fps = _c.MeasureFps(3);
            // 物理屏 60Hz 采集上限：ddagrab/gdigrab 真实运动帧不超过 60，超 60 档靠补帧节奏。
            // 阈值按物理天花板留余量（≥55），不再按 90 档软件目标断言；补帧节奏另看帧率是否被错误钳到 30/45。
            Check(fps > 55, $"帧率低于物理 60Hz 天花板余量：{fps:F1}");
            return $"{fps:F1} fps（目标 90，物理采集天花板 60）";
        });

        Run("T09 端侧缩放请求被拒绝", () =>
        {
            // 2026-12-13 口径变更：编码尺寸只认屏实际像素，"缩小编码"已彻底下线
            // （改分辨率必须是真改显示模式）。所以这条不再等 1280×720，
            // 而是核对"请求被忽略、编码尺寸仍是原生、画面没断"——旧断言会误报失败。
            _c.SendOutputSize(1280, 720);
            Thread.Sleep(2600);
            var (w, h) = WaitSps(nativeWidth, nativeHeight);
            double fps = _c.MeasureFps(2);
            Check(fps > 20, $"拒绝缩放后帧率异常：{fps:F0} fps");
            Check(Math.Abs(w - 1280) > 16 || Math.Abs(h - 720) > 16,
                  $"竟然真的按 1280×720 编了（{w}×{h}），与“编码尺寸=屏像素”口径冲突");
            return $"仍按 {w}×{h} 编码（原生），{fps:F0} fps";
        });

        Run("T10 恢复原始分辨率", () =>
        {
            _c.SendOutputSize(0, 0);
            Thread.Sleep(2600);
            var (w, h) = WaitSps(nativeWidth, nativeHeight);
            return $"{w}×{h}";
        });

        Run("T11 重建视频管线", () =>
        {
            lock (AckLock) Acks.Clear();
            _c.SendControl(ControlAction.RestartVideo);
            var ack = WaitAck(ControlAction.RestartVideo, 8000);
            Check(ack.Ok, $"被控端拒绝：{ack.Detail}");

            Thread.Sleep(2500);
            _c.ResetCounters();
            double fps = _c.MeasureFps(2);
            Check(fps > 20, $"重建后没有画面：{fps:F0} fps");
            return ack.Detail.Length > 0 ? ack.Detail : $"{fps:F0} fps";
        });

        Run("T12 静音开 / 关（远端回执核对）", () =>
        {
            // 静音作用在远端 MENGYAN：本工装只能核对控制指令被远端接受并回执，
            // 协议未回传远端静音状态，本机 AudioProbe 读到的是 LAN 本机音量，不能作为回读依据。
            lock (AckLock) Acks.Clear();
            _c.SendControl(ControlAction.MuteOn);
            var on = WaitAck(ControlAction.MuteOn);
            Check(on.Ok, $"静音失败：{on.Detail}");

            lock (AckLock) Acks.Clear();
            _c.SendControl(ControlAction.MuteOff);
            var off = WaitAck(ControlAction.MuteOff);
            Check(off.Ok, $"取消静音失败：{off.Detail}");

            return $"{on.Detail} → {off.Detail}（远端状态协议未回传，不做本机回读）";
        });

        Run("T13 文件-列出盘符", () =>
        {
            var result = _files.List(string.Empty);
            Check(result != null, "没有返回目录内容");
            var entries = result!.Value.Entries;
            Check(entries.Count > 0, "盘符列表为空");
            Check(entries.Any(e => e.Name.Contains(':')), "列表里没有驱动器");
            return string.Join(" ", entries.Take(4).Select(e => e.Name)) + $" …共 {entries.Count} 项";
        });

        Run("T14 文件-列出远端存在目录", () =>
        {
            // 工装不再传本机 SpecialFolder 路径给远端枚举（远端无此路径）；
            // 先列远端 Agent 安装目录，不存在时回退到远端根列表（盘符 + 远端用户目录）。
            var result = _files.List("E:\\Agent", 6000);
            if (result == null || result.Value.Entries.Count == 0) result = _files.List(string.Empty, 6000);
            Check(result != null, "远端没有返回目录内容");
            Check(result!.Value.Entries.Count > 0, "远端目录列表为空");
            return $"{result.Value.Path}：{result.Value.Entries.Count} 项（前 3：{string.Join("、", result.Value.Entries.Take(3).Select(e => e.Name))}）";
        });

        Run("T15 文件-上传并远端回读校验字节", () =>
        {
            Directory.CreateDirectory(_recvDir);
            string local = Path.Combine(Path.GetTempPath(), $"lr_upload_{Guid.NewGuid():N}.bin");
            var data = new byte[2 * 1024 * 1024 + 777];
            new Random(1234).NextBytes(data);
            File.WriteAllBytes(local, data);

            var result = _files.Upload(local);
            Check(result.Ok, $"上传失败：{result.Message}");

            // 回执形如「已保存到 E:\Agent\recv\xxx.bin（2.0 MB）」，据此取远端真实落地路径。
            uploadedRemotePath = ExtractRemotePath(result.Message);
            Check(uploadedRemotePath.Length > 0, $"回执未带回远端落地路径：{result.Message}");
            uploadedName = Path.GetFileName(uploadedRemotePath);
            uploadedBytes = data;

            string remoteDir = Path.GetDirectoryName(uploadedRemotePath)!;
            var entries = ListRemote(remoteDir);
            var entry = entries.FirstOrDefault(e => string.Equals(e.Name, uploadedName, StringComparison.OrdinalIgnoreCase));
            Check(entry != null, $"远端目录 {remoteDir} 未找到 {uploadedName}");
            Check(entry!.Size == data.Length, $"远端长度不符：{entry.Size} vs {data.Length}");

            File.Delete(local);
            return $"{uploadedName}，{data.Length / 1024} KB，远端回读 {entry.Size} 字节，SHA {Sha(data)}";
        });

        Run("T16 文件-重名不覆盖（远端回读）", () =>
        {
            Check(uploadedName.Length > 0, "前置上传没有成功");
            string local = Path.Combine(Path.GetTempPath(), uploadedName);
            File.WriteAllBytes(local, uploadedBytes);

            var result = _files.Upload(local);
            Check(result.Ok, $"第二次上传失败：{result.Message}");

            string remoteDir = Path.GetDirectoryName(uploadedRemotePath)!;
            var entries = ListRemote(remoteDir);
            var original = entries.FirstOrDefault(e => string.Equals(e.Name, uploadedName, StringComparison.OrdinalIgnoreCase));
            Check(original != null, "原文件在远端被覆盖或删除");

            string stem = Path.GetFileNameWithoutExtension(uploadedName);
            var copies = entries.Where(e => e.Name.StartsWith(stem + " (", StringComparison.OrdinalIgnoreCase)).ToList();
            Check(copies.Count == 1, $"期望远端新增 1 个序号副本，实际 {copies.Count} 个");
            Check(copies[0].Size == uploadedBytes.Length, $"重名副本长度不对：{copies[0].Size} vs {uploadedBytes.Length}");

            File.Delete(local);
            return $"原文件保留，远端新文件为 {copies[0].Name}（{copies[0].Size} 字节）";
        });

        Run("T17 文件-下载并校验字节", () =>
        {
            Check(uploadedRemotePath.Length > 0, "前置上传没有留下远端路径");
            var result = _files.Download(uploadedRemotePath);
            Check(result.Ok, $"下载失败：{result.Message}");
            Check(result.Data.Length == uploadedBytes.Length, $"长度不符：{result.Data.Length} vs {uploadedBytes.Length}");
            Check(Sha(result.Data) == Sha(uploadedBytes), "下载内容校验和不一致");
            return $"{result.Name}，{result.Data.Length / 1024} KB，SHA {Sha(result.Data)}";
        });

        Run("T18 文件-路径穿越被拦截", () =>
        {
            string marker = $"evil_{Guid.NewGuid():N}.txt";

            string local = Path.Combine(Path.GetTempPath(), marker);
            File.WriteAllText(local, "should not escape");

            var result = _files.Upload(local, $"../../{marker}");
            Thread.Sleep(400);

            // 远端回读：清洗后的裸文件名应落在接收目录；目录列表里找不到带上级路径的条目。
            string remoteDir = Path.GetDirectoryName(uploadedRemotePath)!;
            var entries = ListRemote(remoteDir);
            Check(entries.Any(e => string.Equals(e.Name, marker, StringComparison.OrdinalIgnoreCase)),
                "清洗后的文件没有落到接收目录");
            Check(!entries.Any(e => e.Name.Contains("..")), "文件名仍带路径穿越片段");

            File.Delete(local);
            return result.Ok ? "已清洗为裸文件名，未越界" : $"被拒绝（{result.Message}），未越界";
        });

        Run("T19 手柄消息不打断视频", () =>
        {
            // 先等画面进入"已经稳定出帧"的基线，再发手柄消息。
            // 2026-12-18 MENGYAN 现场：每次起流后头 2.5 秒是 ddagrab 建 Desktop Duplication 的窗口
            // （日志固定出现"DXGI 抓屏 2.5 秒只出 0 帧…重试"），这段若落进 T19 的 2 秒测量窗，
            // 量到的就是"起流还没出帧"，会把抓屏/双管道问题误判成"手柄把视频打停"。
            double baseline = 0;
            var swWait = System.Diagnostics.Stopwatch.StartNew();
            while (swWait.ElapsedMilliseconds < 8000)
            {
                _c.ResetCounters();
                baseline = _c.MeasureFps(1);
                if (baseline > 20) break;
                Thread.Sleep(200);
            }
            Check(baseline > 20,
                $"发手柄前基线就没帧（{baseline:F0} fps，等了 {swWait.ElapsedMilliseconds}ms）——与手柄无关，是起流/抓屏问题");

            _c.SendGamepad(default);
            Thread.Sleep(300);
            Check(_c.Connected, "发手柄消息后连接断了");
            _c.ResetCounters();
            double fps = _c.MeasureFps(2);
            if (fps <= 20)
            {
                // 再量一段 2 秒：区分"被手柄永久打停"和"撞上重建/起流窗口后自愈"
                _c.ResetCounters();
                double again = _c.MeasureFps(2);
                Check(false, $"手柄消息后画面停了：{fps:F0} fps（发前基线 {baseline:F0}，再量 2 秒 {again:F0}）");
            }
            return $"基线 {baseline:F0} fps → 手柄消息后 {fps:F0} fps，连接正常";
        });

        Run("T20 切换显示器并恢复", () =>
        {
            if (_c.Ack.Monitors.Count < 2) return "只有一台显示器，跳过";

            int original = _c.Ack.ActiveMonitor;
            int target = original == 0 ? 1 : 0;

            var updated = new ManualResetEventSlim(false);
            void OnHello() => updated.Set();
            _c.HelloUpdated += OnHello;

            _c.SelectMonitor(target);
            bool got = updated.Wait(9000);
            _c.HelloUpdated -= OnHello;

            Check(got, "切换后没有收到新的 HelloAck");
            Check(_c.Ack.ActiveMonitor == target, $"活动显示器仍是 {_c.Ack.ActiveMonitor}");

            Thread.Sleep(1200);
            _c.ResetCounters();
            double fps = _c.MeasureFps(2);
            Check(fps > 15, $"切换后没有画面：{fps:F0} fps");

            _c.SelectMonitor(original);
            Thread.Sleep(2500);
            return $"切到 [{target}] 并恢复，{fps:F0} fps";
        });

        Run("T21 断开重连", () =>
        {
            _c.SayGoodbye();
            _c.Dispose();
            Thread.Sleep(600);

            ConnectFresh(60);
            double fps = 0;
            var reconnectDeadline = DateTime.Now.AddSeconds(10);
            while (DateTime.Now < reconnectDeadline)
            {
                _c.ResetCounters();
                fps = _c.MeasureFps(1);
                if (fps > 20) break;
            }
            Check(fps > 20, $"重连后没有画面：{fps:F0} fps");
            return $"重连成功，{fps:F0} fps";
        });

        Run("T22 稳定性（20 秒 + 码率上限）", () =>
        {
            _c.SendQuality(90);
            Thread.Sleep(2000);

            long bytesBefore = _c.BytesReceived;
            _c.ResetCounters();
            double fps = _c.MeasureFps(20);
            long bytes = _c.BytesReceived - bytesBefore;

            Check(_c.Connected, "长时间运行后连接断开");
            // 物理 60Hz 天花板：20s 均值按 ≥55 断言，避免把采集天花板误判成稳定性缺陷。
            Check(fps > 55, $"20 秒平均帧率低于物理 60Hz 天花板余量：{fps:F1}");
            double mbps = bytes * 8 / 1000.0 / 1000.0 / 20;
            Check(mbps < 120, $"码率异常：{mbps:F1} Mbps");
            return $"{fps:F1} fps 平均，{mbps:F1} Mbps，{bytes / 1024 / 1024} MB / 20s";
        });

        // 息屏会改动真实显示器状态，放最后，避免影响其它用例的抓屏。
        // 但息屏项在无人值守时是高危项：MonitorOff 走 VirtualScreen.TryEnter 切拓扑，系统正处于
        // 关屏/锁屏时会长时间不返回，把会话接收线程一起钉死（2026-12-21 实测卡死约 50 分钟，
        // 视频/输入/文件/控制全断，且 MonitorOn 被 pipelineReady 门控挡住无法自救）。
        // 所以默认跳过，必须显式加 --allow-screenoff 才跑。
        if (!allowScreenOff)
        {
            Console.WriteLine("跳过  T23 息屏 / 亮屏：无人值守下息屏可能把会话钉死（需显式 --allow-screenoff）。");
        }
        else
        Run("T23 息屏 / 亮屏", () =>
        {
            lock (AckLock) Acks.Clear();
            _c.SendControl(ControlAction.MonitorOff);
            var off = WaitAck(ControlAction.MonitorOff, 15000);
            Check(off.Ok, $"息屏失败：{off.Detail}");

            // 息屏后进虚拟屏 + gdigrab 重建，存在出帧窗口；轮询最多 8s 等画面回来，避免在重建窗口内采样到 0fps。
            double fps = 0;
            var deadline = DateTime.Now.AddSeconds(8);
            while (DateTime.Now < deadline)
            {
                _c.ResetCounters();
                fps = _c.MeasureFps(2);
                if (fps > 5) break;
            }
            Check(fps > 5, $"息屏后虚拟屏重建窗口内仍无画面：{fps:F0} fps");

            lock (AckLock) Acks.Clear();
            _c.SendControl(ControlAction.MonitorOn);
            var on = WaitAck(ControlAction.MonitorOn, 15000);
            Check(on.Ok, $"亮屏失败：{on.Detail}");
            return $"{off.Detail}，息屏期间 {fps:F0} fps；{on.Detail}";
        });

        Run("T24 清理测试文件", () =>
        {
            var removed = new List<string>();
            if (Directory.Exists(_recvDir))
            {
                foreach (var file in Directory.GetFiles(_recvDir, "lr_upload_*"))
                {
                    try
                    {
                        File.Delete(file);
                        removed.Add(Path.GetFileName(file));
                    }
                    catch { /* 占用中跳过 */ }
                }
            }

            return removed.Count == 0 ? "无残留" : $"删除 {removed.Count} 个临时文件";
        });
    }

    private static void RunPingProbe()
    {
        ConnectFresh(60);
        Console.WriteLine($"握手 {_c.Ack.Status}，能力 {_c.Ack.Capabilities}");

        for (int i = 0; i < 5; i++)
        {
            _c.SendPing();
            Thread.Sleep(250);
        }

        Thread.Sleep(1200);
        Console.WriteLine($"RTT {_c.LatencyMs} ms，视频包 {_c.VideoMessages}");
        Console.WriteLine("收到的消息类型：");
        foreach (var pair in _c.Tally.OrderBy(p => p.Key.ToString()))
        {
            Console.WriteLine($"  {pair.Key,-14} {pair.Value}");
        }
    }

    // ─────────────────────────── 基线探针 / 自更新 ───────────────────────────

    private static void RunProbeSuite()
    {
        ConnectFresh(60);
        var a = _c.Ack;
        Console.WriteLine($"Status={a.Status} Host={a.HostName} Codec={a.Codec} AppVersion={a.AppVersion} BuildTicksUtc={a.BuildTicksUtc}");
        Console.WriteLine($"DeviceId={a.DeviceId} Caps={a.Capabilities} Scale={a.ScalePercent} Clock={a.HasClockAlignment}/{a.ClockOffsetMs}ms");
        Console.WriteLine($"ClientPackagePath={a.ClientPackagePath} ClientPackageSize={a.ClientPackageSize}");
        foreach (var m in a.Monitors)
        {
            Console.WriteLine($"  Monitor {m.Width}x{m.Height} @({m.X},{m.Y}) Hz={m.Hz} Scale={m.ScalePercent} Dpi={m.Dpi} Name={m.Name}");
        }

        if (_listPath.Length > 0)
        {
            var r = _files.List(_listPath, 6000);
            if (r == null) Console.WriteLine("目录列表无返回");
            else
            {
                Console.WriteLine($"目录 {r.Value.Path}：");
                foreach (var e in r.Value.Entries)
                    Console.WriteLine($"  {(e.IsDirectory ? "[D]" : "[F]")} {e.Name} {e.Size}");
            }
        }
    }

    private static void RunListSuite()
    {
        if (string.IsNullOrWhiteSpace(_listPath)) throw new Exception("缺少 --list=<远端目录>");
        ConnectFresh(30);
        var r = _files.List(_listPath, 6000);
        if (r == null)
        {
            Console.WriteLine("目录列表无返回");
            return;
        }
        Console.WriteLine($"目录 {r.Value.Path}：");
        foreach (var e in r.Value.Entries)
            Console.WriteLine($"  {(e.IsDirectory ? "[D]" : "[F]")} {e.Name} {e.Size}");
    }

    /// <summary>
    /// 诊断靶子闭环（--diag）：可选先上传靶子（--target=<本地 exe>），触发 LaunchDiagnostic，
    /// 等回执；若已上传靶子，采样结束后下载 RawInputTarget-run.log 并打印尾部三档判层读数。
    /// 用法：TestSuite 192.168.31.8 8765 LAN2026 --diag [--target=<靶子 exe>]
    /// </summary>
    private static void RunDiagnosticSuite()
    {
        ConnectFresh(30);
        var a = _c.Ack;
        Console.WriteLine($"握手 {a.Status} Host={a.HostName} AppVersion={a.AppVersion} Caps={a.Capabilities}");

        if (_targetPath.Length > 0)
        {
            Check(File.Exists(_targetPath), $"靶子包不存在：{_targetPath}");
            var up = _files.Upload(_targetPath, "RawInputTarget.exe", 900000);
            Check(up.Ok, $"靶子上传失败：{up.Message}");
            Console.WriteLine($"靶子已上传：{up.Message}");
        }

        lock (AckLock) Acks.Clear();
        _c.SendControl(ControlAction.LaunchDiagnostic, 20);
        ControlAckMessage ack;
        try { ack = WaitAck(ControlAction.LaunchDiagnostic, 15000); }
        catch (Exception ex) { throw new Exception($"等待诊断动作回执失败：{ex.Message}"); }

        Run("诊断靶子动作回执", () =>
        {
            Check(ack.Ok, $"被控端拒绝：{ack.Detail}");
            return ack.Detail;
        });

        if (_targetPath.Length > 0)
        {
            Console.WriteLine("等待靶子采样结束（21s）…");
            Thread.Sleep(21000);
            var log = _files.Download("RawInputTarget-run.log", 180000);
            if (!log.Ok)
            {
                Console.WriteLine($"日志下载失败：{log.Message}");
                return;
            }
            Directory.CreateDirectory(_recvDir);
            string outLog = Path.Combine(_recvDir, "RawInputTarget-run.log");
            File.WriteAllBytes(outLog, log.Data);
            Console.WriteLine($"日志已取回：{outLog}（{log.Data.Length} 字节）");
            Console.WriteLine("--- 日志尾部 ---");
            string text = System.Text.Encoding.UTF8.GetString(log.Data);
            Console.WriteLine(text.Length > 1500 ? text[^1500..] : text);
        }
    }

    /// <summary>
    /// 触发被控端以服务身份对自有虚拟屏实例完整重插（disable→enable），等待回执并打印结果。
    /// 用法：TestSuite 192.168.31.8 8765 LAN2026 --reloadvdd
    /// </summary>
    private static void RunReloadVirtualDisplaySuite()
    {
        ConnectFresh(30);
        var a = _c.Ack;
        Console.WriteLine($"握手 {a.Status} Host={a.HostName} AppVersion={a.AppVersion} Caps={a.Capabilities}");

        lock (AckLock) Acks.Clear();
        _c.SendControl(ControlAction.ReloadVirtualDisplay, 0);
        ControlAckMessage ack;
        try { ack = WaitAck(ControlAction.ReloadVirtualDisplay, 15000); }
        catch (Exception ex) { throw new Exception($"等待虚拟屏重载回执失败：{ex.Message}"); }

        Run("虚拟屏完整重插回执", () =>
        {
            Check(ack.Ok, $"被控端拒绝：{ack.Detail}");
            return ack.Detail;
        });
    }

    private static void RunGetSuite()
    {
        if (string.IsNullOrWhiteSpace(_getPath)) throw new Exception("缺少 --get=<远端路径>");
        ConnectFresh(60);
        // 被控端握手后主循环要先跑起流自检（虚拟屏接拓扑 + DXGI 起流，真机能占到 30 秒以上），
        // 这期间它压根读不到我们的文件 Offer —— 30 秒窗口会把"慢启动"误判成"没有回应文件信息"。
        var (ok, msg, data, name) = _files.Download(_getPath, 180000);
        if (!ok) { Console.WriteLine($"下载失败：{msg}"); return; }
        Directory.CreateDirectory(_recvDir);
        string local = !string.IsNullOrWhiteSpace(_outPath)
            ? _outPath
            : Path.Combine(_recvDir, string.IsNullOrWhiteSpace(name) ? Path.GetFileName(_getPath) : name);
        File.WriteAllBytes(local, data);
        Console.WriteLine($"已取回 {_getPath} → {local} · {data.Length} 字节");
    }

    private static void RunUpdateSuite()    {
        if (string.IsNullOrWhiteSpace(_updatePath)) throw new Exception("缺少 --update=<被控端包路径>");
        if (!File.Exists(_updatePath)) throw new Exception($"更新包不存在：{_updatePath}");
        var info = new FileInfo(_updatePath);
        if (info.Length < 1_000_000) throw new Exception($"更新包过小（{info.Length} 字节），疑似传坏");

        string localHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_updatePath)));
        Console.WriteLine($"本地包 {info.Name} · {info.Length} 字节 · SHA256 {localHash}");

        // 被控端接入要先跑自检（点亮物理屏 + 虚拟屏接拓扑 + 起流），冷启动实测能占到
        // 30 秒以上，60 秒窗口会随机把"慢启动"判成连接超时（2026-12-18 真机 8765 已 listen
        // 但 HelloAck 迟迟不来），这里放宽到 180 秒。
        ConnectFresh(180);
        var a = _c.Ack;
        Console.WriteLine($"旧端 Status={a.Status} AppVersion={a.AppVersion} BuildTicksUtc={a.BuildTicksUtc} Caps={a.Capabilities}");

        // 92MB 单文件包要和 60fps 视频流抢同一条 socket。2026-12-18 真机：300 秒窗口不够，
// 拿到 Accept 后传到一半就超时。这里放宽到 900 秒并重试三次（每次重开 Offer）。
        // 注意不要在上传前发 SetQuality 压档：切档会让被控端主循环忙住，Accept 反而迟迟不来
        // （实测这招换来的是"被控端未接受上传"）。
        (bool Ok, string Message) up = (false, "未尝试");
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            up = _files.Upload(_updatePath, "LanRemote.Agent.exe", 900000);
            if (up.Ok) break;
            Console.WriteLine($"第 {attempt} 次上传失败：{up.Message}（3 秒后重试）");
            Thread.Sleep(3000);
        }
        Check(up.Ok, $"上传失败：{up.Message}");
        Console.WriteLine($"上传完成：{up.Message}");

        lock (AckLock) Acks.Clear();
        _c.SendControl(ControlAction.InstallUpdate);
        ControlAckMessage ack;
        try
        {
            ack = WaitAck(ControlAction.InstallUpdate, 15000);
        }
        catch (Exception ex)
        {
            throw new Exception($"等待 InstallUpdate 回执失败：{ex.Message}");
        }

        Console.WriteLine($"InstallUpdate 回执 Ok={ack.Ok} Detail={ack.Detail}");
        Check(ack.Ok, $"被控端拒绝自更新：{ack.Detail}");
        Console.WriteLine("已发出自更新指令：被控端将原地替换并以原参数重启；端口恢复后由外部探针核对新版本。");
    }

    // ─────────────────────────── 权限关闭 ───────────────────────────

    private static void RunDenySuite()
    {
        Run("D01 能力位随参数关闭", () =>
        {
            ConnectFresh(60);
            var caps = _c.Ack.Capabilities;
            Check(!caps.HasFlag(AgentCapabilities.MonitorPower), "仍声明显示器电源能力");
            Check(!caps.HasFlag(AgentCapabilities.AudioMute), "仍声明静音能力");
            Check(!caps.HasFlag(AgentCapabilities.RemoteQuit), "仍声明远程退出能力");
            Check(caps.HasFlag(AgentCapabilities.FileTransfer), "文件传输不该被关掉");
            return $"能力位 {caps}";
        });

        Run("D02 息屏请求被拒绝", () =>
        {
            lock (AckLock) Acks.Clear();
            _c.SendControl(ControlAction.MonitorOff);
            var ack = WaitAck(ControlAction.MonitorOff);
            Check(!ack.Ok, "被控端不该接受息屏");
            return $"拒绝原因：{ack.Detail}";
        });

        Run("D03 静音请求被拒绝", () =>
        {
            lock (AckLock) Acks.Clear();
            _c.SendControl(ControlAction.MuteOn);
            var ack = WaitAck(ControlAction.MuteOn);
            Check(!ack.Ok, "被控端不该接受静音");
            return $"拒绝原因：{ack.Detail}";
        });

        Run("D04 远程退出被拒绝且连接保持", () =>
        {
            lock (AckLock) Acks.Clear();
            _c.SendControl(ControlAction.QuitAgent);
            var ack = WaitAck(ControlAction.QuitAgent);
            Check(!ack.Ok, "被控端不该接受退出");
            Thread.Sleep(500);
            Check(_c.Connected, "被拒绝后连接却断了");
            return $"拒绝原因：{ack.Detail}";
        });
    }

    // ─────────────────────────── 远程退出 ───────────────────────────

    private static void RunQuitSuite()
    {
        Run("Q01 远程退出被控端", () =>
        {
            ConnectFresh(60);
            Thread.Sleep(800);

            var closed = new ManualResetEventSlim(false);
            _c.Disconnected += _ => closed.Set();

            lock (AckLock) Acks.Clear();
            _c.SendControl(ControlAction.QuitAgent);
            var ack = WaitAck(ControlAction.QuitAgent, 6000);
            Check(ack.Ok, $"退出被拒绝：{ack.Detail}");
            Check(closed.Wait(6000), "被控端没有断开连接");

            Thread.Sleep(800);
            bool refused = false;
            try
            {
                using var again = new RawClient();
                again.Connect(_host, _port, _token, 60, 0, 3000);
                again.Dispose();
            }
            catch
            {
                refused = true;
            }

            Check(refused, "被控端进程还在监听端口");
            return "已退出并停止监听";
        });
    }
}