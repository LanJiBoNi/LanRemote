namespace LanRemote.UnitTests;

/// <summary>测试用的小工具（保持无依赖，别让它长成第二个产品代码）。</summary>
internal sealed class Tests
{
    /// <summary>严格递增且无重复。档位表被写坏时，升降档一定会出怪事，所以先卡这一条。</summary>
    public bool IsStrictlyIncreasing(int[] values)
    {
        for (int i = 1; i < values.Length; i++)
        {
            if (values[i] <= values[i - 1]) return false;
        }

        return values.Length > 0;
    }
}

/// <summary>记录写出顺序的内存流；排空线程的停靠由 <see cref="FramedConnection.TestDrainGate"/> 在写锁外完成，不占写锁。</summary>
internal sealed class ParkingStream : Stream
{
    private readonly MemoryStream _backing = new();
    private int _writesStarted;
    public int WritesStarted => Volatile.Read(ref _writesStarted);
    public byte[] Written => _backing.ToArray();

    public override bool CanRead => false;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => _backing.Length;
    public override long Position { get => _backing.Position; set => _backing.Position = value; }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        Interlocked.Increment(ref _writesStarted);
        _backing.Write(buffer, offset, count);
    }

    public override void Flush() { }
}

internal static class FrameLabelExtractor
{
    /// <summary>从分帧字节流里取每帧载荷首字节（测试用单字节标签），按写出顺序返回。</summary>
    public static List<int> Extract(byte[] data)
    {
        var labels = new List<int>();
        int offset = 0;
        while (offset + 5 <= data.Length)
        {
            int len = BitConverter.ToInt32(data, offset + 1);
            if (len < 0 || offset + 5 + len > data.Length) break;
            if (len >= 1) labels.Add(data[offset + 5]);
            offset += 5 + len;
        }
        return labels;
    }
}