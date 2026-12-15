using System.Buffers;
using LanRemote.Shared;

namespace LanRemote.Agent.Encoding;

/// <summary>
/// 兜底编码器：不做压缩，只发送“发生变化的矩形区域”原始 BGRA。
/// 适用于没有 ffmpeg 的环境；静态桌面占用极低，全屏动画会明显占带宽。
/// </summary>
public sealed unsafe class RawDiffEncoder : IVideoEncoder
{
    private const int TileSize = 64;

    private byte[] _previous = Array.Empty<byte>();
    private int _width;
    private int _height;
    private int _stride;
    private Action<EncodedPacket>? _onPacket;
    private bool _forceKeyframe = true;
    private long _frameCounter;

    public VideoCodec Codec => VideoCodec.RawBgra;

    public string Name => "raw-bgra-diff";

    public void Start(int width, int height, int fps, int bitrateKbps, Action<EncodedPacket> onPacket)
    {
        _width = width;
        _height = height;
        _stride = width * 4;
        _onPacket = onPacket;
        _previous = new byte[_stride * height];
        _forceKeyframe = true;
    }

    public void RequestKeyframe() => _forceKeyframe = true;

    /// <summary>兜底差分通路不接 ffmpeg 帧戳；尾段四字段写 0，聚合按不可测 N/A。</summary>
    public void CaptureStamp(uint captureMs, long captureQpcTicks) { }

    public void PushFrame(IntPtr bits, int stride, int width, int height)
    {
        if (_onPacket == null || width != _width || height != _height) return;

        var current = new ReadOnlySpan<byte>((void*)bits, _stride * height);
        _frameCounter++;

        int tilesX = (_width + TileSize - 1) / TileSize;
        int tilesY = (_height + TileSize - 1) / TileSize;

        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;

        if (_forceKeyframe)
        {
            minX = 0;
            minY = 0;
            maxX = tilesX - 1;
            maxY = tilesY - 1;
        }
        else
        {
            for (int ty = 0; ty < tilesY; ty++)
            {
                int y0 = ty * TileSize;
                int th = Math.Min(TileSize, _height - y0);

                for (int tx = 0; tx < tilesX; tx++)
                {
                    int x0 = tx * TileSize;
                    int tw = Math.Min(TileSize, _width - x0);
                    int bytes = tw * 4;

                    bool dirty = false;
                    for (int row = 0; row < th; row++)
                    {
                        int offset = (y0 + row) * _stride + x0 * 4;
                        if (!current.Slice(offset, bytes).SequenceEqual(_previous.AsSpan(offset, bytes)))
                        {
                            dirty = true;
                            break;
                        }
                    }

                    if (!dirty) continue;
                    if (tx < minX) minX = tx;
                    if (tx > maxX) maxX = tx;
                    if (ty < minY) minY = ty;
                    if (ty > maxY) maxY = ty;
                }
            }
        }

        if (maxX < 0)
        {
            // 画面无变化，节省带宽
            return;
        }

        int rx = minX * TileSize;
        int ry = minY * TileSize;
        int rw = Math.Min((maxX + 1) * TileSize, _width) - rx;
        int rh = Math.Min((maxY + 1) * TileSize, _height) - ry;

        bool keyframe = _forceKeyframe;
        int payloadSize = VideoPayload.RawHeaderSize + rw * rh * 4;

        byte[] buffer = ArrayPool<byte>.Shared.Rent(payloadSize);
        VideoPayload.WriteRawHeader(buffer, keyframe, (uint)(_frameCounter * 16), rx, ry, rw, rh);

        int destination = VideoPayload.RawHeaderSize;
        for (int row = 0; row < rh; row++)
        {
            int source = (ry + row) * _stride + rx * 4;
            current.Slice(source, rw * 4).CopyTo(buffer.AsSpan(destination));
            destination += rw * 4;
        }

        current.CopyTo(_previous);
        _forceKeyframe = false;

        var packet = new EncodedPacket(buffer, payloadSize, keyframe, VideoCodec.RawBgra);
        try
        {
            _onPacket(packet);
        }
        finally
        {
            packet.Dispose();
        }
    }

    public void Dispose()
    {
        _previous = Array.Empty<byte>();
        _onPacket = null;
    }
}