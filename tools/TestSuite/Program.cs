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
            if (args[i] is "--deny" or "--quit" or "--full" or "--ping" or "--mute" or "--input" or "--latency" or "--discover" or "--parse") _mode = args[i][2..];
            else if (args[i].StartsWith("--drive=")) { _mode = "drive"; _drive = args[i]["--drive=".Length..]; }
            else if (args[i].StartsWith("--recv-dir=")) _recvDir = args[i]["--recv-dir=".Length..];
        }

        if (_recvDir.Length == 0)
        {
            _recvDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LanRemote");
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
                case "parse":
                    RunParseSuite();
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

    private static (int W, int H) RequireSps(byte[] nal, string label)
    {
        var size = SpsParser.Parse(nal);
        if (size == null) throw new Exception($"{label}：SPS 解析失败（关键帧 {nal.Length} 字节）");
        return size.Value;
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

    // ─────────────────────────── 全量 ───────────────────────────

    private static void RunFullSuite()
    {
        int nativeWidth = 0;
        int nativeHeight = 0;
        string uploadedName = string.Empty;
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
            var (w, h) = RequireSps(nal, "原始分辨率");
            Check(Math.Abs(w - nativeWidth) <= 16 && Math.Abs(h - nativeHeight) <= 16,
                $"编码尺寸 {w}×{h} 与桌面 {nativeWidth}×{nativeHeight} 不符");
            return $"{w}×{h}";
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

        Run("T08 动态升帧到 90", () =>
        {
            _c.SendQuality(90);
            Thread.Sleep(3500);
            _c.ResetCounters();
            double fps = _c.MeasureFps(3);
            Check(fps is > 78 and < 100, $"期望约 90 fps，实测 {fps:F1}");
            return $"{fps:F1} fps";
        });

        Run("T09 端侧缩放 1280×720", () =>
        {
            _c.SendOutputSize(1280, 720);
            // 重建编码器要 1~2 秒，这段时间内到达的关键帧仍然是旧尺寸，必须等新管线起来
            Thread.Sleep(2600);
            var (w, h) = WaitSps(1280, 720);
            double fps = _c.MeasureFps(2);
            Check(fps > 20, $"缩放后帧率异常：{fps:F0} fps");
            return $"{w}×{h}，{fps:F0} fps";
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

        Run("T12 静音开 / 关（读回真实状态）", () =>
        {
            bool original = false;
            bool readable = AudioProbe.TryGetMute(out original);

            lock (AckLock) Acks.Clear();
            _c.SendControl(ControlAction.MuteOn);
            var on = WaitAck(ControlAction.MuteOn);
            Check(on.Ok, $"静音失败：{on.Detail}");

            bool muted = false;
            if (readable)
            {
                Thread.Sleep(300);
                Check(AudioProbe.TryGetMute(out muted) && muted, "系统静音状态没有变化");
            }

            lock (AckLock) Acks.Clear();
            _c.SendControl(ControlAction.MuteOff);
            var off = WaitAck(ControlAction.MuteOff);
            Check(off.Ok, $"取消静音失败：{off.Detail}");

            if (readable)
            {
                Thread.Sleep(300);
                bool after = true;
                Check(AudioProbe.TryGetMute(out after) && !after, "取消静音后状态没有恢复");
                if (original) AudioProbe.SetMute(true);
            }

            return readable ? $"{on.Detail} → {off.Detail}（已核对系统状态）" : "被控端确认，但本机无法读回音量状态";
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

        Run("T14 文件-列出用户目录", () =>
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var result = _files.List(home);
            Check(result != null, "没有返回目录内容");
            Check(result!.Value.Entries.Count > 0, "用户目录列表为空");
            return $"{result.Value.Entries.Count} 项（前 3：{string.Join("、", result.Value.Entries.Take(3).Select(e => e.Name))}）";
        });

        Run("T15 文件-上传并校验字节", () =>
        {
            Directory.CreateDirectory(_recvDir);
            string local = Path.Combine(Path.GetTempPath(), $"lr_upload_{Guid.NewGuid():N}.bin");
            var data = new byte[2 * 1024 * 1024 + 777];
            new Random(1234).NextBytes(data);
            File.WriteAllBytes(local, data);

            var before = new HashSet<string>(Directory.GetFiles(_recvDir).Select(Path.GetFileName)!);
            var result = _files.Upload(local);
            Check(result.Ok, $"上传失败：{result.Message}");

            var after = Directory.GetFiles(_recvDir)
                .Where(f => !before.Contains(Path.GetFileName(f)))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ToList();
            Check(after.Count > 0, "接收目录里没有新增文件");

            uploadedName = Path.GetFileName(after[0]);
            uploadedBytes = File.ReadAllBytes(after[0]);
            Check(uploadedBytes.Length == data.Length, $"长度不符：{uploadedBytes.Length} vs {data.Length}");
            Check(Sha(uploadedBytes) == Sha(data), "内容校验和不一致");

            File.Delete(local);
            return $"{uploadedName}，{data.Length / 1024} KB，SHA {Sha(data)}";
        });

        Run("T16 文件-重名不覆盖", () =>
        {
            Check(uploadedName.Length > 0, "前置上传没有成功");
            string local = Path.Combine(Path.GetTempPath(), uploadedName);
            File.WriteAllBytes(local, uploadedBytes);

            var before = new HashSet<string>(Directory.GetFiles(_recvDir).Select(Path.GetFileName)!);
            var result = _files.Upload(local);
            Check(result.Ok, $"第二次上传失败：{result.Message}");

            var added = Directory.GetFiles(_recvDir)
                .Select(Path.GetFileName)
                .Where(n => n != null && !before.Contains(n))
                .ToList();
            Check(added.Count == 1, $"期望新增 1 个文件，实际 {added.Count} 个");
            Check(added[0]!.Contains(" (1)"), $"新文件没有加序号：{added[0]}");
            Check(File.Exists(Path.Combine(_recvDir, uploadedName)), "原文件被覆盖或删除");
            Check(File.ReadAllBytes(Path.Combine(_recvDir, added[0]!)).Length == uploadedBytes.Length,
                "重名副本长度不对");

            File.Delete(local);
            return $"原文件保留，新文件为 {added[0]}";
        });

        Run("T17 文件-下载并校验字节", () =>
        {
            string remote = Path.Combine(_recvDir, uploadedName);
            var result = _files.Download(remote);
            Check(result.Ok, $"下载失败：{result.Message}");
            Check(result.Data.Length == uploadedBytes.Length, $"长度不符：{result.Data.Length} vs {uploadedBytes.Length}");
            Check(Sha(result.Data) == Sha(uploadedBytes), "下载内容校验和不一致");
            return $"{result.Name}，{result.Data.Length / 1024} KB，SHA {Sha(result.Data)}";
        });

        Run("T18 文件-路径穿越被拦截", () =>
        {
            string marker = $"evil_{Guid.NewGuid():N}.txt";
            string outside = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), marker);
            if (File.Exists(outside)) File.Delete(outside);

            string local = Path.Combine(Path.GetTempPath(), marker);
            File.WriteAllText(local, "should not escape");

            var result = _files.Upload(local, $"../../{marker}");
            Thread.Sleep(400);

            Check(!File.Exists(outside), "文件被写到了接收目录之外！");
            string inside = Path.Combine(_recvDir, marker);
            Check(File.Exists(inside), "清洗后的文件没有落到接收目录");

            File.Delete(local);
            File.Delete(inside);
            return result.Ok ? "已清洗为裸文件名，未越界" : $"被拒绝（{result.Message}），未越界";
        });

        Run("T19 手柄消息不打断视频", () =>
        {
            _c.SendGamepad(default);
            Thread.Sleep(300);
            Check(_c.Connected, "发手柄消息后连接断了");
            _c.ResetCounters();
            double fps = _c.MeasureFps(2);
            Check(fps > 20, $"手柄消息后画面停了：{fps:F0} fps");
            return $"连接正常，{fps:F0} fps";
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
            Thread.Sleep(1500);
            _c.ResetCounters();
            double fps = _c.MeasureFps(2);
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
            Check(fps > 80, $"20 秒平均帧率过低：{fps:F1}");
            double mbps = bytes * 8 / 1000.0 / 1000.0 / 20;
            Check(mbps < 120, $"码率异常：{mbps:F1} Mbps");
            return $"{fps:F1} fps 平均，{mbps:F1} Mbps，{bytes / 1024 / 1024} MB / 20s";
        });

        // 息屏会改动真实显示器状态，放最后，避免影响其它用例的抓屏
        Run("T23 息屏 / 亮屏", () =>
        {
            lock (AckLock) Acks.Clear();
            _c.SendControl(ControlAction.MonitorOff);
            var off = WaitAck(ControlAction.MonitorOff, 15000);
            Check(off.Ok, $"息屏失败：{off.Detail}");
            Thread.Sleep(1500);

            double fps = _c.MeasureFps(2);
            Check(fps > 5, $"息屏后画面停了：{fps:F0} fps");

            lock (AckLock) Acks.Clear();
            _c.SendControl(ControlAction.MonitorOn);
            var on = WaitAck(ControlAction.MonitorOn, 15000);
            Check(on.Ok, $"亮屏失败：{on.Detail}");
            return $"{off.Detail}，息屏期间仍 {fps:F0} fps；{on.Detail}";
        });

        Run("T24 清理测试文件", () =>
        {
            var removed = new List<string>();
            if (Directory.Exists(_recvDir))
            {
                foreach (var file in Directory.GetFiles(_recvDir, "lr_upload_*.bin"))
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