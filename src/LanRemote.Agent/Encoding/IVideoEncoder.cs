using System.Buffers;
using LanRemote.Shared;

namespace LanRemote.Agent.Encoding;

/// <summary>一帧编码结果。Buffer 来自 ArrayPool，用完必须 Dispose 归还。</summary>
public sealed class EncodedPacket : IDisposable
{
    private byte[]? _buffer;

    public EncodedPacket(byte[] buffer, int length, bool keyframe, VideoCodec codec)
    {
        _buffer = buffer;
        Length = length;
        Keyframe = keyframe;
        Codec = codec;
    }

    public byte[] Buffer => _buffer ?? throw new ObjectDisposedException(nameof(EncodedPacket));

    public int Length { get; }

    public bool Keyframe { get; }

    public VideoCodec Codec { get; }

    public ReadOnlySpan<byte> Span => Buffer.AsSpan(0, Length);

    public void Dispose()
    {
        var b = _buffer;
        _buffer = null;
        if (b != null) ArrayPool<byte>.Shared.Return(b);
    }
}

/// <summary>视频编码器抽象。实现负责把屏幕帧转成可直接发送的消息体。</summary>
public interface IVideoEncoder : IDisposable
{
    VideoCodec Codec { get; }

    /// <summary>人类可读的编码器描述，例如 "h264_nvenc (GPU)"。</summary>
    string Name { get; }

    void Start(int width, int height, int fps, int bitrateKbps, Action<EncodedPacket> onPacket);

    /// <summary>送入一帧 BGRA（top-down）。可能阻塞，用于自然背压。</summary>
    void PushFrame(IntPtr bits, int stride, int width, int height);

    /// <summary>
    /// 喂入上一帧的采集完成时刻：对齐轴 ms（<paramref name="captureMs"/>）+ 本机 QPC tick
    /// （<paramref name="captureQpcTicks"/>），出包时打 e2e 帧戳。QPC tick 只用于同机差值，
    /// 禁止跨机传递；不可测/未对齐路径传 0，聚合整段按 N/A。
    /// </summary>
    void CaptureStamp(uint captureMs, long captureQpcTicks);

    /// <summary>请求下一个关键帧（客户端花屏或重连时使用）。</summary>
    void RequestKeyframe();
}