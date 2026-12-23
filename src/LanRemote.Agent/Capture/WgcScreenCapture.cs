using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SharpGen.Runtime;
using LanRemote.Shared;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using D3DDevice = Vortice.Direct3D11.ID3D11Device;

namespace LanRemote.Agent.Capture;

[ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IGraphicsCaptureItemInterop
{
    [PreserveSig] int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr result);

    [PreserveSig] int CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr result);
}

[ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDirect3DDxgiInterfaceAccess
{
    [PreserveSig] int GetInterface(ref Guid iid, out IntPtr ppv);
}

/// <summary>
/// Windows Graphics Capture (WGC) 抓屏 + D3D11 计算着色器 GPU 转 NV12 + 三缓冲回读。
/// 系统合成后的 GPU 纹理在显存内直接缩放到输出尺寸并转成 NV12（只回读 1.5B/像素），
/// 由 H264Encoder 的 rawvideo nv12 管道直送 NVENC；不再走 BGRA 4B/像素管道（3440×1440 只能 ~104fps）。
/// 不依赖 DXGI Desktop Duplication，避开 IddCx 虚拟屏 ddagrab 行跨距错位；帧事件跟随屏刷新，可真实 120/144Hz。
/// </summary>
public sealed unsafe class WgcScreenCapture : IScreenCapture
{
    private const int SlotCount = 3;
    private const string ShaderSource = """
        Texture2D<float4> tex : register(t0);
        SamplerState samp : register(s0);
        RWTexture2D<float> outY : register(u0);
        RWTexture2D<float2> outUV : register(u1);

        float3 SampleAt(uint x, uint y, uint w, uint h)
        {
            float2 uv = (float2(x, y) + 0.5) / float2(w, h);
            return tex.SampleLevel(samp, uv, 0).rgb;
        }

        [numthreads(8, 8, 1)]
        void main(uint3 id : SV_DispatchThreadID)
        {
            uint outW, outH;
            outY.GetDimensions(outW, outH);
            if (id.x >= outW || id.y >= outH) return;
            float3 c = SampleAt(id.x, id.y, outW, outH);
            float y = 0.299 * c.r + 0.587 * c.g + 0.114 * c.b;
            outY[id.xy] = saturate((16.0 + y * 219.0) / 255.0);
            if ((id.x & 1) == 0 && (id.y & 1) == 0)
            {
                float3 cc = SampleAt(id.x + 1, id.y + 1, outW, outH);
                float yy = 0.299 * cc.r + 0.587 * cc.g + 0.114 * cc.b;
                float u = (cc.b - yy) / 1.772;
                float v = (cc.r - yy) / 1.402;
                outUV[id.xy >> 1] = float2(
                    saturate((128.0 + u * 224.0) / 255.0),
                    saturate((128.0 + v * 224.0) / 255.0));
            }
        }
        """;

    private static readonly Guid CaptureItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid Texture2DIid = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    [DllImport("combase.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void WindowsCreateString(string source, int length, out IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(IntPtr hstring, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("d3d11.dll", PreserveSig = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    private readonly object _gate = new();
    private readonly object _d3dGate = new();
    private readonly IntPtr[] _slots = new IntPtr[SlotCount];
    private readonly D3DDevice _device;
    private readonly ID3D11DeviceContext _context;
    private readonly Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice _winrtDevice;
    private readonly Direct3D11CaptureFramePool _pool;
    private readonly GraphicsCaptureSession _session;
    private ID3D11Texture2D? _inputCopy;
    private ID3D11Texture2D? _yTex;
    private ID3D11Texture2D? _uvTex;
    private ID3D11Texture2D? _stagingY;
    private ID3D11Texture2D? _stagingUV;
    private ID3D11UnorderedAccessView? _uavY;
    private ID3D11UnorderedAccessView? _uavUV;
    private ID3D11ComputeShader? _shader;
    private ID3D11SamplerState? _sampler;
    private int _texWidth;
    private int _texHeight;
    private int _readingSlot = -1;
    private int _readySlot = -1;
    private int _writingSlot = -1;
    private long _frames;
    /// <summary>源纹理能否直接建 SRV（能则省掉每帧一次整幅 CopyResource）。</summary>
    private bool _directSrv = true;
    private bool _disposed;
    private bool _warnedSize;
    private bool _warnedError;

    public WgcScreenCapture(MonitorInfo monitor, int outWidth = 0, int outHeight = 0)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        Width = Math.Max(2, (outWidth > 0 ? outWidth : monitor.Width) & ~1);
        Height = Math.Max(2, (outHeight > 0 ? outHeight : monitor.Height) & ~1);
        Stride = Width; // NV12 紧凑平面布局，不分行跨距；PushFrame 按 width*height*3/2 读取
        FrameBytes = Width * Height * 3 / 2;
        for (int i = 0; i < SlotCount; i++)
        {
            _slots[i] = Marshal.AllocHGlobal(FrameBytes);
            NativeMemory.Clear((void*)_slots[i], (nuint)FrameBytes);
        }

        var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };
        _device = D3D11.D3D11CreateDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels);
        _context = _device.ImmediateContext;
        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        int hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out IntPtr winrtPtr);
        if (hr != 0 || winrtPtr == IntPtr.Zero) throw new InvalidOperationException($"CreateDirect3D11DeviceFromDXGIDevice 0x{hr:X8}");
        _winrtDevice = MarshalInterface<Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice>.FromAbi(winrtPtr);

        IntPtr hmon = MonitorFromPoint(new POINT
        {
            X = monitor.X + monitor.Width / 2,
            Y = monitor.Y + monitor.Height / 2,
        }, 2);
        if (hmon == IntPtr.Zero) throw new InvalidOperationException($"找不到显示器 {monitor.Name} 的 HMONITOR");
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        WindowsCreateString(className, className.Length, out IntPtr hstring);
        Guid interopIid = typeof(IGraphicsCaptureItemInterop).GUID;
        hr = RoGetActivationFactory(hstring, ref interopIid, out IntPtr factoryPtr);
        WindowsDeleteString(hstring);
        if (hr != 0 || factoryPtr == IntPtr.Zero) throw new InvalidOperationException($"WGC 激活失败 0x{hr:X8}");
        var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factoryPtr);
        Guid itemIid = CaptureItemIid;
        hr = interop.CreateForMonitor(hmon, ref itemIid, out IntPtr itemPtr);
        Marshal.Release(factoryPtr);
        if (hr != 0 || itemPtr == IntPtr.Zero) throw new InvalidOperationException($"CreateForMonitor 0x{hr:X8}");
        var item = MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPtr);
        Marshal.Release(itemPtr);

        var size = item.Size;
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
        _session = _pool.CreateCaptureSession(item);
        _session.IsCursorCaptureEnabled = false;
        _pool.FrameArrived += OnFrameArrived;
        _session.StartCapture();
    }

    public int Width { get; }

    public int Height { get; }

    public int Stride { get; }

    public int FrameBytes { get; }

    public bool IsNv12 => true;

    public IntPtr Bits
    {
        get
        {
            int slot = Volatile.Read(ref _readingSlot);
            return slot >= 0 ? _slots[slot] : _slots[0];
        }
    }

    public long Frames => Interlocked.Read(ref _frames);

    public bool WaitForFirstFrame(int timeoutMs)
    {
        long until = Environment.TickCount64 + Math.Max(1, timeoutMs);
        lock (_gate)
        {
            while (!_disposed && _readySlot < 0 && _readingSlot < 0)
            {
                int left = (int)(until - Environment.TickCount64);
                if (left <= 0) break;
                Monitor.Wait(_gate, Math.Min(left, 100));
            }
            return _readySlot >= 0 || _readingSlot >= 0;
        }
    }

    public ReadOnlySpan<byte> Capture()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(WgcScreenCapture));
        lock (_gate)
        {
            if (_readySlot < 0 && _readingSlot < 0)
            {
                long until = Environment.TickCount64 + 1200;
                while (!_disposed && _readySlot < 0 && _readingSlot < 0)
                {
                    int left = (int)(until - Environment.TickCount64);
                    if (left <= 0) break;
                    Monitor.Wait(_gate, Math.Min(left, 100));
                }
            }

            if (_readySlot >= 0)
            {
                _readingSlot = _readySlot;
                _readySlot = -1;
            }

            int slot = _readingSlot;
            if (slot < 0) throw new InvalidOperationException("WGC 未收到任何帧");
            return new ReadOnlySpan<byte>((void*)_slots[slot], FrameBytes);
        }
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (Volatile.Read(ref _disposed)) return;
        try
        {
            using var frame = sender.TryGetNextFrame();
            if (frame == null) return;
            var access = WinRT.CastExtensions.As<IDirect3DDxgiInterfaceAccess>(frame.Surface);
            Guid texIid = Texture2DIid;
            int hr = access.GetInterface(ref texIid, out IntPtr texPtr);
            if (hr != 0 || texPtr == IntPtr.Zero) return;
            using var tex = new ID3D11Texture2D(texPtr);

            int slot = -1;
            lock (_gate)
            {
                // 背压：上一帧还没被主循环取走，就不再转换这一帧。
                // 屏刷新 120/144Hz 而编码只要 60fps 时，旧实现会把刷新出来的每一帧都做一遍
                // "整幅 BGRA 拷贝 + 计算着色器转 NV12 + 回读 + 行拷贝"，一半算力纯属白烧，
                // 还会和同一块 GPU 上的 3D 游戏抢带宽。这里只保证"永远有一帧可用"，
                // 消费端多快，转换就多快，不额外丢内容（桌面静止时来的那一帧照样会转）。
                if (_readySlot >= 0) return;
                for (int i = 0; i < SlotCount; i++)
                {
                    if (i != _readingSlot && i != _readySlot && i != _writingSlot)
                    {
                        slot = i;
                        _writingSlot = slot;
                        break;
                    }
                }
            }
            if (slot < 0) return;

            bool ok = false;
            try
            {
                lock (_d3dGate)
                {
                    if (_disposed) return;
                    EnsureGpuPipeline(tex);
                    // 源纹理能直接当 SRV 采样时就不再整幅 CopyResource 一次（4K 一帧 33MB 带宽），
                    // 这一步在 3D 游戏满载时会明显拖低出帧；驱动不允许时自动退回拷贝路径。
                    ID3D11ShaderResourceView srv;
                    if (_directSrv)
                    {
                        try
                        {
                            srv = _device.CreateShaderResourceView(tex, null);
                        }
                        catch (Exception)
                        {
                            _directSrv = false;
                            Log.Info("[WGC] 源纹理不支持直接采样，回到 GPU 拷贝路径（只提示一次）");
                            _context.CopyResource(_inputCopy!, tex);
                            srv = _device.CreateShaderResourceView(_inputCopy!, null);
                        }
                    }
                    else
                    {
                        _context.CopyResource(_inputCopy!, tex);
                        srv = _device.CreateShaderResourceView(_inputCopy!, null);
                    }
                    var samplers = new[] { _sampler! };
                    var srvs = new[] { srv };
                    var uavs = new[] { _uavY!, _uavUV! };
                    _context.CSSetShader(_shader!, null, 0);
                    _context.CSSetSamplers(0, 1, samplers);
                    _context.CSSetShaderResources(0, 1, srvs);
                    _context.CSSetUnorderedAccessViews(0, 2, uavs);
                    uint dx = (uint)((Width + 7) / 8);
                    uint dy = (uint)((Height + 7) / 8);
                    _context.Dispatch(dx, dy, 1);
                    _context.CSSetUnorderedAccessViews(0, 2, new ID3D11UnorderedAccessView[2]);
                    _context.CSSetShaderResources(0, 1, new ID3D11ShaderResourceView[1]);
                    _context.CSSetShader((ID3D11ComputeShader?)null, (ID3D11ClassInstance[]?)null, 0);
                    _context.CopyResource(_stagingY!, _yTex!);
                    _context.CopyResource(_stagingUV!, _uvTex!);
                    srv.Dispose();

                    byte* dst = (byte*)_slots[slot];
                    var mapY = _context.Map(_stagingY!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                    int copyY = Math.Min(Width, (int)mapY.RowPitch);
                    for (int y = 0; y < Height; y++)
                    {
                        Buffer.MemoryCopy((byte*)mapY.DataPointer + (long)y * mapY.RowPitch,
                            dst + (long)y * Width, Width, copyY);
                    }
                    _context.Unmap(_stagingY!, 0);

                    byte* uvDst = dst + (long)Width * Height;
                    int uvHeight = Height / 2;
                    var mapUV = _context.Map(_stagingUV!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                    int copyUV = Math.Min(Width, (int)mapUV.RowPitch);
                    for (int y = 0; y < uvHeight; y++)
                    {
                        Buffer.MemoryCopy((byte*)mapUV.DataPointer + (long)y * mapUV.RowPitch,
                            uvDst + (long)y * Width, Width, copyUV);
                    }
                    _context.Unmap(_stagingUV!, 0);
                }

                lock (_gate)
                {
                    if (_disposed) return;
                    _readySlot = slot;
                    _writingSlot = -1;
                    Interlocked.Increment(ref _frames);
                    Monitor.PulseAll(_gate);
                }
                ok = true;
            }
            finally
            {
                if (!ok)
                {
                    lock (_gate)
                    {
                        if (_writingSlot == slot) _writingSlot = -1;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!_warnedError)
            {
                _warnedError = true;
                Log.Warn($"[WGC] 抓帧异常（只记首次）：{ex.Message}");
            }
        }
    }

    private void EnsureGpuPipeline(ID3D11Texture2D tex)
    {
        var d = tex.Description;
        if (_inputCopy != null && _texWidth == (int)d.Width && _texHeight == (int)d.Height) return;
        _inputCopy?.Dispose();
        _yTex?.Dispose();
        _uvTex?.Dispose();
        _stagingY?.Dispose();
        _stagingUV?.Dispose();
        _uavY?.Dispose();
        _uavUV?.Dispose();
        _shader?.Dispose();
        _sampler?.Dispose();
        _texWidth = (int)d.Width;
        _texHeight = (int)d.Height;
        if (_texWidth != Width || _texHeight != Height)
        {
            if (!_warnedSize)
            {
                _warnedSize = true;
                Log.Info($"[WGC] GPU 缩放输出：{_texWidth}×{_texHeight} → {Width}×{Height}");
            }
        }

        _inputCopy = _device.CreateTexture2D(new Texture2DDescription(
            Format.B8G8R8A8_UNorm, d.Width, d.Height, 1, 1, BindFlags.ShaderResource, ResourceUsage.Default, CpuAccessFlags.None));
        _yTex = _device.CreateTexture2D(new Texture2DDescription(
            Format.R8_UNorm, (uint)Width, (uint)Height, 1, 1, BindFlags.UnorderedAccess, ResourceUsage.Default, CpuAccessFlags.None));
        _uvTex = _device.CreateTexture2D(new Texture2DDescription(
            Format.R8G8_UNorm, (uint)(Width / 2), (uint)(Height / 2), 1, 1, BindFlags.UnorderedAccess, ResourceUsage.Default, CpuAccessFlags.None));
        _stagingY = _device.CreateTexture2D(new Texture2DDescription(
            Format.R8_UNorm, (uint)Width, (uint)Height, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
        _stagingUV = _device.CreateTexture2D(new Texture2DDescription(
            Format.R8G8_UNorm, (uint)(Width / 2), (uint)(Height / 2), 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
        _uavY = _device.CreateUnorderedAccessView(_yTex, null);
        _uavUV = _device.CreateUnorderedAccessView(_uvTex, null);
        _sampler = _device.CreateSamplerState(SamplerDescription.LinearClamp);
        byte[] bytecode = CompileShader(ShaderSource, "main", "cs_5_0");
        fixed (byte* p = bytecode)
        {
            _shader = _device.CreateComputeShader(p, (nuint)bytecode.Length, null);
        }
    }

    private static byte[] CompileShader(string source, string entry, string profile)
    {
        byte[] src = System.Text.Encoding.UTF8.GetBytes(source);
        Result hr;
        Blob code;
        Blob errors;
        fixed (byte* p = src)
        {
            hr = Compiler.Compile((void*)p, (nuint)src.Length, null, null, null,
                entry, profile, ShaderFlags.None, EffectFlags.None, out code, out errors);
        }
        string errText = errors is not null && errors.BufferPointer != IntPtr.Zero
            ? Marshal.PtrToStringAnsi(errors.BufferPointer) ?? string.Empty : string.Empty;
        errors?.Dispose();
        if (hr.Failure || code is null)
        {
            code?.Dispose();
            throw new InvalidOperationException($"D3DCompile 失败 {hr} {errText.Trim()}");
        }
        try
        {
            int len = (int)(nuint)code.BufferSize;
            byte[] result = new byte[len];
            Marshal.Copy(code.BufferPointer, result, 0, result.Length);
            return result;
        }
        finally
        {
            code.Dispose();
        }
    }

    private static void ReleaseCom(IntPtr p) { }

    public void Dispose()
    {
        lock (_d3dGate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _pool.FrameArrived -= OnFrameArrived; } catch { /* 忽略 */ }
            try { _session.Dispose(); } catch { /* 忽略 */ }
            try { _pool.Dispose(); } catch { /* 忽略 */ }
            try { _shader?.Dispose(); } catch { /* 忽略 */ }
            try { _sampler?.Dispose(); } catch { /* 忽略 */ }
            try { _uavY?.Dispose(); } catch { /* 忽略 */ }
            try { _uavUV?.Dispose(); } catch { /* 忽略 */ }
            try { _inputCopy?.Dispose(); } catch { /* 忽略 */ }
            try { _yTex?.Dispose(); } catch { /* 忽略 */ }
            try { _uvTex?.Dispose(); } catch { /* 忽略 */ }
            try { _stagingY?.Dispose(); } catch { /* 忽略 */ }
            try { _stagingUV?.Dispose(); } catch { /* 忽略 */ }
            try { _context.Dispose(); } catch { /* 忽略 */ }
            try { _device.Dispose(); } catch { /* 忽略 */ }
        }

        lock (_gate)
        {
            for (int i = 0; i < SlotCount; i++)
            {
                if (_slots[i] != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(_slots[i]);
                    _slots[i] = IntPtr.Zero;
                }
            }
            Monitor.PulseAll(_gate);
        }
    }
}