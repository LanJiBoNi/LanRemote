namespace LanRemote.Shared.Audio;

/// <summary>一帧待播放的 PCM（48kHz/16bit/2ch，<see cref="AudioFormat.BytesPerFrame"/> 字节）。</summary>
public sealed class AudioFrame
{
    public uint Seq { get; init; }
    public ulong TicksMs { get; init; }
    public byte[] Pcm { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// 控制端有界抖动缓冲：FIFO，满了丢最旧帧并计数。
/// 容量由上层按目标缓冲深度（ms）/ 帧长（<see cref="AudioFormat.FrameMs"/>）换算成帧数；
/// 超过迟到阈值的帧由播放侧按时间戳再丢一道。
/// </summary>
public sealed class JitterBuffer
{
    private readonly Queue<AudioFrame> _queue = new();
    private readonly object _lock = new();
    private readonly int _maxFrames;
    private long _droppedOldest;

    public JitterBuffer(int maxFrames = 8)
    {
        _maxFrames = Math.Max(1, maxFrames);
    }

    public int Count { get { lock (_lock) return _queue.Count; } }

    /// <summary>当前缓冲对应的音频时长（ms）。</summary>
    public int BufferedMs => Count * AudioFormat.FrameMs;

    /// <summary>累计"队列满挤掉最旧帧"的次数。</summary>
    public long TakeDroppedOldest() => Interlocked.Exchange(ref _droppedOldest, 0);

    public void Enqueue(AudioFrame frame)
    {
        lock (_lock)
        {
            while (_queue.Count >= _maxFrames)
            {
                _queue.Dequeue();
                Interlocked.Increment(ref _droppedOldest);
            }

            _queue.Enqueue(frame);
        }
    }

    public bool TryDequeue(out AudioFrame frame)
    {
        lock (_lock)
        {
            if (_queue.Count == 0)
            {
                frame = null!;
                return false;
            }

            frame = _queue.Dequeue();
            return true;
        }
    }

    public void Clear()
    {
        lock (_lock) _queue.Clear();
    }
}
