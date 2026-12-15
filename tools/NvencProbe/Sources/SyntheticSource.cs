using System.Runtime.InteropServices;
using NvencProbe.D3D;
using NvencProbe.Nvenc;

namespace NvencProbe.Sources;

/// <summary>
/// 不依赖桌面的合成来源：D3D11 暂存纹理生成随时间变化的渐变/色块，
/// CopyResource 到 GPU 默认纹理；编码侧直接喂该 GPU 纹理，无 CPU 回读。
/// </summary>
internal sealed class SyntheticSource : IFrameSource
{
    private readonly int _w, _h, _fps;
    private readonly bool _is444;
    private IntPtr _device, _context, _adapter, _staging, _gpu;

    public IntPtr Device => _device;
    public IntPtr DeviceContext => _context;
    public IntPtr Texture2D => _gpu;
    public NvBufferFormat InputFormat => _is444 ? NvBufferFormat.Ayuv : NvBufferFormat.Nv12;
    public int Width => _w;
    public int Height => _h;

    public SyntheticSource(int w, int h, int fps, bool is444)
    {
        _w = w; _h = h; _fps = fps; _is444 = is444;
    }

    public int Create(out string error)
    {
        int hr = D3D11Native.CreateDevice(out _device, out _context, out _adapter, out uint fl, out error);
        if (hr != 0) return hr;

        uint format = _is444 ? DxgiFormat.Ayuv : DxgiFormat.Nv12;

        var stagingDesc = new D3D11Texture2DDesc
        {
            Width = (uint)_w, Height = (uint)_h, MipLevels = 1, ArraySize = 1,
            Format = format, SampleCount = 1, SampleQuality = 0,
            Usage = D3D11Native.UsageStaging, BindFlags = 0,
            CpuAccessFlags = D3D11Native.CpuAccessWrite, MiscFlags = 0,
        };
        hr = D3D11Native.CreateTexture2D(_device, in stagingDesc, out _staging);
        if (hr != 0) { error = $"创建暂存纹理失败 HRESULT=0x{hr:X8}"; return hr; }

        var gpuDesc = new D3D11Texture2DDesc
        {
            Width = (uint)_w, Height = (uint)_h, MipLevels = 1, ArraySize = 1,
            Format = format, SampleCount = 1, SampleQuality = 0,
            Usage = D3D11Native.UsageDefault, BindFlags = D3D11Native.BindShaderResource,
            CpuAccessFlags = 0, MiscFlags = 0,
        };
        hr = D3D11Native.CreateTexture2D(_device, in gpuDesc, out _gpu);
        if (hr != 0) { error = $"创建 GPU 纹理失败 HRESULT=0x{hr:X8}"; return hr; }

        error = null;
        return 0;
    }

    public unsafe bool NextFrame(uint frameIdx, out string error)
    {
        error = null;
        double t = frameIdx / (double)_fps;

        int hr = D3D11Native.Map(_context, _staging, D3D11Native.MapWrite, out var mapped);
        if (hr != 0) { error = $"Map 暂存纹理失败 HRESULT=0x{hr:X8}"; return false; }

        try
        {
            uint rp = mapped.RowPitch;
            double blockCx = _w / 2.0 + Math.Sin(t * 1.7) * (_w / 3.0);
            double blockCy = _h / 2.0 + Math.Cos(t * 1.1) * (_h / 4.0);
            const double blockHalf = 80;
            int fi = (int)frameIdx;

            byte* p = (byte*)mapped.PData;

            if (_is444)
            {
                // AYUV 内存字节序：[V, U, Y, A]
                for (int y = 0; y < _h; y++)
                {
                    byte* row = p + y * rp;
                    bool inY = Math.Abs(y - blockCy) < blockHalf;
                    for (int x = 0; x < _w; x++)
                    {
                        bool inside = inY && Math.Abs(x - blockCx) < blockHalf;
                        byte Y = (byte)(90 + ((x + 3 * y + fi) % 120));
                        byte* px = row + x * 4;
                        if (inside)
                        {
                            px[0] = 210; px[1] = 50; px[2] = 190; px[3] = 255;
                        }
                        else
                        {
                            px[0] = 128; px[1] = 128; px[2] = Y; px[3] = 255;
                        }
                    }
                }
            }
            else
            {
                // Y 平面
                for (int y = 0; y < _h; y++)
                {
                    byte* row = p + y * rp;
                    bool inY = Math.Abs(y - blockCy) < blockHalf;
                    for (int x = 0; x < _w; x++)
                    {
                        bool inside = inY && Math.Abs(x - blockCx) < blockHalf;
                        row[x] = inside ? (byte)190 : (byte)(90 + ((x + 3 * y + fi) % 120));
                    }
                }
                // UV 平面（NV12 交错：U V U V）
                byte* uv = p + rp * _h;
                for (int y = 0; y < _h / 2; y++)
                {
                    byte* row = uv + y * rp;
                    bool inY = Math.Abs(y * 2 - blockCy) < blockHalf;
                    for (int x = 0; x < _w / 2; x++)
                    {
                        bool inside = inY && Math.Abs(x * 2 - blockCx) < blockHalf;
                        row[2 * x] = inside ? (byte)50 : (byte)128;
                        row[2 * x + 1] = inside ? (byte)210 : (byte)128;
                    }
                }
            }
        }
        finally
        {
            D3D11Native.Unmap(_context, _staging);
        }

        D3D11Native.CopyResource(_context, _gpu, _staging);
        return true;
    }

    public void Dispose()
    {
        if (_gpu != IntPtr.Zero) Marshal.Release(_gpu);
        if (_staging != IntPtr.Zero) Marshal.Release(_staging);
        if (_adapter != IntPtr.Zero) Marshal.Release(_adapter);
        if (_context != IntPtr.Zero) Marshal.Release(_context);
        if (_device != IntPtr.Zero) Marshal.Release(_device);
    }
}
