using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using NvencProbe.D3D;
using NvencProbe.Nvenc;
using NvencProbe.Sources;

namespace NvencProbe;

internal static class Program
{
    private sealed class Options
    {
        public int Width = 2560;
        public int Height = 1600;
        public int Fps = 30;
        public int Seconds = 5;
        public bool Is444;
        public string Source = "synthetic";
        public string Out = "probe.hevc";
        public string ThreadPriority = "normal";   // normal | high（High，不是 Realtime）
        public string Multipass = "disabled";        // disabled | qres（TWO_PASS_QUARTER_RESOLUTION）
    }

    private static int Main(string[] args)
    {
        var opt = Parse(args);
        var swTotal = Stopwatch.StartNew();

        long totalFrames = 0;
        ulong totalBytes = 0;
        double totalEncodeMs = 0;
        TimeSpan cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
        int processorCount = Environment.ProcessorCount;

        IFrameSource source = null;
        NvEncoder encoder = null;
        Stream outStream = null;
        IntPtr persistentRegistered = IntPtr.Zero;

        // 线程优先级：High（ThreadPriority.Highest），不使用 Realtime。
        // HAGS 开启且显存接近满时，Realtime + 显存满可能导致驱动冻结编码器；High 为安全档。
        if (opt.ThreadPriority == "high")
            Thread.CurrentThread.Priority = ThreadPriority.Highest;

        try
        {
            // 1) 加载 NVENC API
            var api = new NvencApi();
            NvStatus st = api.Load();
            if (st != NvStatus.Success)
            {
                Console.WriteLine($"[FATAL] 加载 nvEncodeAPI64.dll 失败，status={st} ({(int)st})");
                return 1;
            }
            uint maxVer = api.MaxSupportedVersion;
            Console.WriteLine($"[INFO] NVENC API 已加载，GetMaxSupportedVersion=0x{maxVer:X8} " +
                              $"(major={(maxVer >> 4) & 0xF}, minor={maxVer & 0xF})，本地 API 版本 {NvVersion.Major}.{NvVersion.Minor}");

            // multipass 开关：qres -> TWO_PASS_QUARTER_RESOLUTION（对标 ffmpeg -multipass qres）
            var multipass = opt.Multipass == "qres" ? NvMultiPass.TwoPassQuarter : NvMultiPass.Disabled;

            Console.WriteLine($"[INFO] 配置: source={opt.Source} {opt.Width}x{opt.Height}@{opt.Fps}fps " +
                              $"chroma={(opt.Is444 ? "444" : "420")} duration={opt.Seconds}s " +
                              $"threadPriority={opt.ThreadPriority} multipass={opt.Multipass}");

            // 2) 创建来源
            if (opt.Source == "dxgi")
            {
                var dxgi = new DxgiSource(opt.Width, opt.Height);
                int hr = dxgi.Create(out string dxgiErr);
                if (hr != 0) { Console.WriteLine($"[FATAL] dxgi 来源初始化失败: {dxgiErr}"); return 1; }
                source = dxgi;

                if (!dxgi.NextFrame(0, out string nfErr))
                {
                    Console.WriteLine($"[FATAL] dxgi 首帧获取失败: {nfErr}"); return 1;
                }
                D3D11Native.GetTexture2DDesc(source.Texture2D, out var desc);
                opt.Width = (int)desc.Width;
                opt.Height = (int)desc.Height;
                Console.WriteLine($"[INFO] 桌面复制纹理尺寸 {opt.Width}x{opt.Height}，格式=0x{desc.Format:X}，输入格式={source.InputFormat}");
            }
            else
            {
                var syn = new SyntheticSource(opt.Width, opt.Height, opt.Fps, opt.Is444);
                int hr = syn.Create(out string synErr);
                if (hr != 0) { Console.WriteLine($"[FATAL] synthetic 来源初始化失败: {synErr}"); return 1; }
                source = syn;
            }

            // dxgi 桌面纹理为打包 RGB，编码器内部转 420；不强制开 444。
            bool use444 = opt.Is444 && source is not DxgiSource;

            // 3) 打开编码器
            encoder = new NvEncoder(api);
            int bitrateKbps = use444 ? 20000 : 25000;
            st = encoder.Open(source.Device, opt.Width, opt.Height, opt.Fps, use444,
                source.InputFormat, bitrateKbps, cq: 24, gopLength: 120, multiPass: multipass);
            if (st != NvStatus.Success)
            {
                Console.WriteLine($"[FATAL] NvEncoder.Open 失败: status={st} ({(int)st})，调用点=OpenEncodeSessionEx/InitializeEncoder");
                return 1;
            }
            Console.WriteLine("[INFO] 编码会话已初始化（HEVC, P1, ULL, VBR, cq24, gop120, IPP, zeroReorderDelay）");

            // 电源/延迟模式说明（依据本地 nvEncodeAPI.h 实际字段，不臆造）：
            // NVENC API 13.1 头文件未暴露独立的电源/P-State/时钟性能字段；
            // 低延迟/高性能侧由 tuningInfo=ULTRA_LOW_LATENCY + preset P1 + zeroReorderDelay 覆盖。
            // GPU P-State/功耗/时钟治理属 NVML/驱动/OS 层，不在 nvEncodeAPI 范围内。
            Console.WriteLine("[NOTE] 电源/P-State：nvEncodeAPI.h 未提供独立电源字段；高性能低延迟已由 ULL tuning + P1 + zeroReorderDelay 表达。");

            st = encoder.CreateBitstreamBuffer(out IntPtr bitstreamBuf);
            if (st != NvStatus.Success)
            {
                Console.WriteLine($"[FATAL] CreateBitstreamBuffer 失败: status={st} ({(int)st})");
                return 1;
            }

            // 4) 持久注册合成纹理；dxgi 每帧临时注册
            bool perFrameRegister = source is DxgiSource;
            if (!perFrameRegister)
            {
                st = encoder.RegisterTexture(source.Texture2D, out persistentRegistered);
                if (st != NvStatus.Success)
                {
                    Console.WriteLine($"[FATAL] RegisterTexture 失败: status={st} ({(int)st})，调用点=nvEncRegisterResource");
                    return 1;
                }
            }

            outStream = new FileStream(opt.Out, FileMode.Create, FileAccess.Write, FileShare.None);
            double deadlineSec = opt.Seconds;
            int frameCap = opt.Seconds * opt.Fps * 4; // 安全上限，防止异常死循环

            // 5) 主循环（按墙钟时长驱动）+ 每秒指标
            long secFrames = 0, secBytes = 0;
            double secEncodeMs = 0;
            var secWall = Stopwatch.StartNew();
            TimeSpan secCpu = Process.GetCurrentProcess().TotalProcessorTime;

            // 每秒 fps 样本，用于末尾最低 fps / 不达标秒数 / 掉零秒数统计。
            var secFpsSamples = new List<double>();
            double targetFps = opt.Fps;
            double acceptRatio = 0.95; // 出帧 ≥ 目标 95%
            long zeroDropSeconds = 0;
            long belowThresholdSeconds = 0;

            for (uint idx = 0; idx < frameCap; idx++)
            {
                if (!source.NextFrame(idx, out string frameErr))
                {
                    // 桌面复制偶发超时：短暂等待后重试，不计入失败帧
                    if (frameErr.Contains("TIMEOUT")) { Thread.Sleep(5); idx--; continue; }
                    Console.WriteLine($"[FATAL] 取帧失败: {frameErr}"); return 1;
                }

                IntPtr registered = persistentRegistered;
                if (perFrameRegister)
                {
                    st = encoder.RegisterTexture(source.Texture2D, out registered);
                    if (st != NvStatus.Success)
                    {
                        Console.WriteLine($"[FATAL] 每帧 RegisterTexture 失败: status={st} ({(int)st})"); return 1;
                    }
                }

                var encSw = Stopwatch.StartNew();
                st = encoder.EncodeFrame(registered, idx, forceIdr: idx == 0, outputSpsPps: idx == 0,
                    out byte[] annexB, out var picType, out int encBytes);
                encSw.Stop();

                if (perFrameRegister)
                    encoder.UnregisterResource(registered);

                if (st == NvStatus.NeedMoreInput)
                {
                    // 编码器内部缓存尚未出帧，不计输出
                    continue;
                }
                if (st != NvStatus.Success)
                {
                    Console.WriteLine($"[FATAL] EncodePicture 失败: status={st} ({(int)st}) frame={idx}");
                    return 1;
                }

                if (annexB.Length > 0)
                {
                    outStream.Write(annexB, 0, annexB.Length);
                    secBytes += annexB.Length;
                    totalBytes += (ulong)annexB.Length;
                }
                totalEncodeMs += encSw.Elapsed.TotalMilliseconds;
                totalFrames++;
                secFrames++;
                secEncodeMs += encSw.Elapsed.TotalMilliseconds;

                // 每秒一行指标（含 UTC epoch ms，便于外侧 nvidia-smi 按时间戳对齐 GPU util）
                if (secWall.Elapsed.TotalSeconds >= 1.0)
                {
                    double secElapsed = secWall.Elapsed.TotalSeconds;
                    TimeSpan cpuNow = Process.GetCurrentProcess().TotalProcessorTime;
                    double cpuDeltaSec = (cpuNow - secCpu).TotalSeconds;
                    double fps = secFrames / secElapsed;
                    double avgMs = secFrames > 0 ? secEncodeMs / secFrames : 0;
                    double cpuPct = processorCount > 0 ? cpuDeltaSec / secElapsed / processorCount * 100.0 : 0;
                    long tsMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                    secFpsSamples.Add(fps);
                    if (fps <= 0.0) zeroDropSeconds++;
                    if (fps < acceptRatio * targetFps) belowThresholdSeconds++;

                    Console.WriteLine($"[METRIC] t={secWall.Elapsed.TotalSeconds,7:F2}s ts={tsMs} frames={secFrames,-5} " +
                                       $"fps={fps,7:F2} cpu={cpuPct,6:F2}% avgEncode={avgMs,7:F3}ms bytes={secBytes}");
                    secFrames = 0; secBytes = 0; secEncodeMs = 0;
                    secWall.Restart();
                    secCpu = cpuNow;
                }

                // 达到墙钟时长即退出
                if (swTotal.Elapsed.TotalSeconds >= deadlineSec)
                    break;
            }

            // 6) 冲刷内部缓存（同步/无 B 帧配置下每帧已即时解锁，无队列残留；Flush 为空操作）
            st = encoder.Flush(out byte[] tail, out int tailBytes);
            if (st == NvStatus.Success && tail.Length > 0)
            {
                outStream.Write(tail, 0, tail.Length);
                totalBytes += (ulong)tail.Length;
            }
            outStream.Flush();

            swTotal.Stop();
            TimeSpan cpuTotal = Process.GetCurrentProcess().TotalProcessorTime - cpuBefore;
            double totalElapsed = swTotal.Elapsed.TotalSeconds;
            double avgFps = totalFrames / totalElapsed;
            double avgEncodeMs = totalFrames > 0 ? totalEncodeMs / totalFrames : 0;
            double avgBitrate = totalBytes * 8.0 / totalElapsed / 1_000_000.0;
            double avgCpuPct = processorCount > 0 ? cpuTotal.TotalSeconds / totalElapsed / processorCount * 100.0 : 0;
            double minFps = secFpsSamples.Count > 0 ? secFpsSamples.Min() : 0;

            Console.WriteLine("===== SUMMARY =====");
            Console.WriteLine($"[SUMMARY] 总帧数={totalFrames} 平均fps={avgFps:F2} 平均每帧编码={avgEncodeMs:F3}ms");
            Console.WriteLine($"[SUMMARY] 码流总字节={totalBytes} 平均码率={avgBitrate:F2} Mbps 总耗时={totalElapsed:F2}s");
            Console.WriteLine($"[SUMMARY] 进程CPU累计={cpuTotal.TotalSeconds:F2}s 平均CPU={avgCpuPct:F2}%（{processorCount} 逻辑核）");
            Console.WriteLine($"[SUMMARY] 最低秒级fps={minFps:F2} 目标={targetFps:F0} 达标线(95%)={acceptRatio * targetFps:F2}");
            Console.WriteLine($"[SUMMARY] 低于达标线秒数={belowThresholdSeconds} 掉零(fps=0)秒数={zeroDropSeconds} 统计秒数={secFpsSamples.Count}");
            Console.WriteLine($"[SUMMARY] 线程优先级={opt.ThreadPriority} multipass={opt.Multipass}");
            Console.WriteLine($"[SUMMARY] 输出文件={Path.GetFullPath(opt.Out)}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FATAL] 未捕获异常: {ex.GetType().Name}: {ex.Message}");
            Console.WriteLine(ex.StackTrace);
            return 1;
        }
        finally
        {
            if (outStream != null) outStream.Dispose();
            if (encoder != null) encoder.Dispose();
            if (source != null) source.Dispose();
        }
    }

    private static Options Parse(string[] args)
    {
        var opt = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--width": opt.Width = int.Parse(args[++i]); break;
                case "--height": opt.Height = int.Parse(args[++i]); break;
                case "--fps": opt.Fps = int.Parse(args[++i]); break;
                case "--seconds": opt.Seconds = int.Parse(args[++i]); break;
                case "--duration": opt.Seconds = int.Parse(args[++i]); break;
                case "--chroma": opt.Is444 = args[++i] == "444"; break;
                case "--source": opt.Source = args[++i]; break;
                case "--out": opt.Out = args[++i]; break;
                case "--thread-priority": opt.ThreadPriority = args[++i]; break;
                case "--multipass": opt.Multipass = args[++i]; break;
            }
        }
        if (opt.Source != "dxgi" && opt.Source != "synthetic")
            throw new ArgumentException("source 必须是 dxgi 或 synthetic");
        if (opt.ThreadPriority != "normal" && opt.ThreadPriority != "high")
            throw new ArgumentException("thread-priority 必须是 normal 或 high");
        if (opt.Multipass != "disabled" && opt.Multipass != "qres")
            throw new ArgumentException("multipass 必须是 disabled 或 qres");
        return opt;
    }
}
