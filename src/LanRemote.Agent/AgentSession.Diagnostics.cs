using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LanRemote.Agent.Capture;
using LanRemote.Agent.Encoding;
using LanRemote.Agent.Input;
using LanRemote.Agent.Net;
using LanRemote.Agent.SystemTools;
using LanRemote.Shared;
using LanRemote.Shared.Diag;
using LanRemote.Shared.Roles;
using LanRemote.Shared.Video;

namespace LanRemote.Agent;

public sealed partial class AgentSession
{
    /// <summary>④ 本会话的排障档案（E:\Agent\diag\&lt;yyyymmdd-HHmmss&gt;-session.log）。</summary>
    private SessionDiag? _diag;
    private Thread? _diagThread;
    private volatile bool _diagRunning;
    /// <summary>每 200ms 采样线程看到的上一次快照（算增量 fps / 字节速率）。</summary>
    private long _diagLastFrames;
    private long _diagLastBytes;
    private long _diagLastPushed;

    // ─────────────────────── ④ 会话排障日志（diag） ───────────────────────

    /// <summary>
    /// 每个会话一份可读排障档案。被控端固定 E:\Agent\diag（E: 盘不存在时退回 &lt;exe&gt;\diag，
    /// 绝不允许因为写不了日志就把远控搞坏）。文件名带时间戳，目录只保留最近 10 份。
    /// </summary>
    private void OpenSessionDiag()
    {
        try
        {
            string? root = null;
            try { if (Directory.Exists(@"E:\Agent")) root = @"E:\Agent\diag"; } catch { root = null; }

            _diag = SessionDiag.Open("agent", root) ?? SessionDiag.Open("agent", null);
            SessionDiag.Current = _diag;

            if (_diag?.Path is { } p)
            {
                Log.Info($"[诊断] 会话排障日志：{p}");
                _diag.Note($"[会话] 起始 模式表兜底=fps {_options.Fps} 允许关屏={_options.AllowMonitorPower} "
                           + $"ffmpeg={_ffmpegPath ?? "未知"} 显示器数={_monitors.Count}");
            }
            else
            {
                Log.Warn("[诊断] 会话排障日志打不开（E:\\Agent 与 exe 目录都不可写），远控功能不受影响");
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[诊断] 打开会话日志失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 每 200ms 一行采样：采集 fps / 编码 fps / 发送字节 / 在途帧。
    /// 单独一条低优先级线程：不占统计循环的节拍，也不和看门狗抢 _pipelineGate。
    /// </summary>
    private void StartDiagSampling()
    {
        if (_diag == null || _diagThread != null) return;

        _diagRunning = true;
        _diagLastTicks = Environment.TickCount64;
        _diagLastFrames = Interlocked.Read(ref _framesSent);
        _diagLastPushed = Interlocked.Read(ref _pushFrameCount);
        _diagLastBytes = _conn?.BytesSent ?? 0;

        _diagThread = new Thread(() =>
        {
            while (_diagRunning && _running)
            {
                try
                {
                    Thread.Sleep(200);
                    var diag = _diag;
                    if (!_diagRunning || diag == null) break;

                    long now = Environment.TickCount64;
                    long frames = Interlocked.Read(ref _framesSent);
                    long pushed = Interlocked.Read(ref _pushFrameCount);
                    long bytes = _conn?.BytesSent ?? 0;
                    double sec = Math.Max(0.001, (now - _diagLastTicks) / 1000.0);

                    int encFps = (int)((frames - _diagLastFrames) / sec);
                    int capFps = (int)((pushed - _diagLastPushed) / sec);
                    long bps = (long)((bytes - _diagLastBytes) / sec);
                    long queued = Math.Max(0, pushed - frames);

                    string path = _capture == null ? "ffmpeg(DXGI/gdigrab 进程内)" 
                        : _capture is GdiCaptureSource ? "GDI(.NET BitBlt)" : "其它";
                    string enc = _encoder is H264Encoder e
                        ? $"{e.Name}/{(e.EffectiveTrueColor ? "4:4:4" : "nv12")}/{e.EffectiveFps}fps"
                        : "无";

                    diag.Sample($"[采样] 采集≈{capFps}fps 编码={encFps}fps 发送={bps / 1024}KB/s "
                                + $"在途={queued} 抓屏={path} 编码器={enc} 请求={_maxFps}fps");

                    _diagLastFrames = frames;
                    _diagLastPushed = pushed;
                    _diagLastBytes = bytes;
                    _diagLastTicks = now;
                }
                catch
                {
                    // 采样线程绝不能把会话拖垮
                }
            }
        })
        { IsBackground = true, Name = "session-diag" };
        _diagThread.Start();
    }

    /// <summary>会话结束：写"本次会话结论"（撕裂重建、失败档位、平均有效 fps），再关文件。</summary>
    private void CloseSessionDiag(string why)
    {
        try
        {
            _diagRunning = false;

            var diag = _diag;
            if (diag == null) return;

            double avgFps = 0.0;
            try
            {
                long started = Interlocked.Read(ref _encoderStartedTicks);
                if (started > 0)
                {
                    double secs = Math.Max(1.0, (Environment.TickCount64 - started) / 1000.0);
                    avgFps = Interlocked.Read(ref _framesSent) / secs;
                }
            }
            catch { /* 结论里 fps 拿不到就写 0 */ }

            string enc = _encoder is H264Encoder e2 ? $"{e2.Name}/{e2.EffectiveFps}fps" : "无管道";
            diag.Summarize(avgFps, $"结束原因={why} 编码器={enc} 请求fps={_maxFps} 真彩={_trueColor}");
            diag.Dispose();
            _diag = null;
            if (ReferenceEquals(SessionDiag.Current, diag)) SessionDiag.Current = null;
        }
        catch
        {
            // 收尾失败不影响会话退出
        }
    }

    private static ulong SampleHash(ReadOnlySpan<byte> frame)
    {
        // 抽样哈希：每 32 字节取一个 32 位字，兼顾速度与灵敏度
        const int step = 32;
        ulong hash = 1469598103934665603UL;
        for (int i = 0; i + 4 <= frame.Length; i += step)
        {
            hash ^= BinaryPrimitives.ReadUInt32LittleEndian(frame.Slice(i, 4));
            hash *= 1099511628211UL;
        }
        return hash;
    }
}
