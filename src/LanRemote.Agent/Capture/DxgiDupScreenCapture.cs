using System.Runtime.InteropServices;
using SharpGen.Runtime;
using LanRemote.Shared;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using D3DDevice = Vortice.Direct3D11.ID3D11Device;

namespace LanRemote.Agent.Capture;

/// <summary>
/// 虚拟屏 GPU 抓屏后备：直接用 DXGI Desktop Duplication（不走 WGC / 不走 ffmpeg ddagrab）。
/// WGC 在 SYSTEM 会话里 CreateForMonitor 会报 0x80070424（缺少每用户 CaptureService），
/// ffmpeg ddagrab 在 IddCx 虚拟屏上又按错误行跨距读帧出现斜纹；
/// 这里自己按纹理真实 RowPitch 拷贝、用计算着色器在显存里转 NV12 再回读 1.5B/像素，
/// 回读走三缓冲，主循环按编码帧率取最新帧，虚拟屏 120Hz 也能吃完。
/// </summary>
public sealed unsafe class DxgiDupScreenCapture : IScreenCapture
{
    private const int SlotCount = 3;
    private const string ShaderSource = """
        Texture2D<float4> tex : register(t0);
        RWTexture2D<float> outY : register(u0);
        RWTexture2D<float2> outUV : register(u1);

        // 用 Load 直接取纹素，避免线性采样每像素 4 次过滤；GPU 正在跑 3D 游戏时
        // 抓屏着色器越轻，和游戏抢算力的影响越小。
        [numthreads(8, 8, 1)]
        void main(uint3 id : SV_DispatchThreadID)
        {
            uint outW, outH;
            outY.GetDimensions(outW, outH);
            if (id.x >= outW || id.y >= outH) return;
            float3 c = tex.Load(int3(id.xy, 0)).rgb;
            float y = 0.299 * c.r + 0.587 * c.g + 0.114 * c.b;
            outY[id.xy] = saturate((16.0 + y * 219.0) / 255.0);
            if ((id.x & 1) == 0 && (id.y & 1) == 0)
            {
                uint x1 = min(id.x + 1, outW - 1);
                uint y1 = min(id.y + 1, outH - 1);
                float3 cc = (c + tex.Load(int3(x1, id.y, 0)).rgb + tex.Load(int3(id.x, y1, 0)).rgb
                           + tex.Load(int3(x1, y1, 0)).rgb) * 0.25;
                float yy = 0.299 * cc.r + 0.587 * cc.g + 0.114 * cc.b;
                float u = (cc.b - yy) / 1.772;
                float v = (cc.r - yy) / 1.402;
                outUV[id.xy >> 1] = float2(
                    saturate((128.0 + u * 224.0) / 255.0),
                    saturate((128.0 + v * 224.0) / 255.0));
            }
        }
        """;

    private readonly object _gate = new();
    private readonly object _d3dGate = new();
    private readonly IntPtr[] _slots = new IntPtr[SlotCount];
    private readonly D3DDevice _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDXGIOutputDuplication _dup;
    private readonly Thread _thread;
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
    private long _lastFrameTicks;
    private bool _hasFrame;
    private bool _disposed;
    private int _threadDead;
    private bool _warnedError;
    private bool _warnedSize;
    private readonly string _target;
    private bool _loggedFirst;
    private bool _loggedTimeout;
    private long _timeoutCount;

    public DxgiDupScreenCapture(MonitorInfo monitor, int outWidth = 0, int outHeight = 0)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        _target = $"{monitor.Name} {monitor.Width}×{monitor.Height} @({monitor.X},{monitor.Y})";
        Width = Math.Max(2, (outWidth > 0 ? outWidth : monitor.Width) & ~1);
        Height = Math.Max(2, (outHeight > 0 ? outHeight : monitor.Height) & ~1);
        Stride = Width;
        FrameBytes = Width * Height * 3 / 2;
        for (int i = 0; i < SlotCount; i++)
        {
            _slots[i] = Marshal.AllocHGlobal(FrameBytes);
            NativeMemory.Clear((void*)_slots[i], (nuint)FrameBytes);
        }

        var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        IDXGIAdapter1? matchedAdapter = null;
        IDXGIOutput? matchedOutput = null;
        for (uint ai = 0; ai < 32 && matchedOutput == null; ai++)
        {
            if (factory.EnumAdapters1(ai, out IDXGIAdapter1 adapter).Failure) break;
            for (uint oi = 0; oi < 16; oi++)
            {
                if (adapter.EnumOutputs(oi, out IDXGIOutput output).Failure) break;
                var desc = output.Description;
                string name = desc.DeviceName?.TrimEnd('\0') ?? string.Empty;
                var r = desc.DesktopCoordinates;
                bool nameMatch = !string.IsNullOrEmpty(monitor.Name)
                                 && string.Equals(name, monitor.Name, StringComparison.OrdinalIgnoreCase);
                bool rectMatch = r.Right - r.Left == monitor.Width && r.Bottom - r.Top == monitor.Height
                                 && r.Left == monitor.X && r.Top == monitor.Y;
                if (nameMatch || rectMatch)
                {
                    matchedAdapter = adapter;
                    matchedOutput = output;
                    break;
                }
                output.Dispose();
            }
            if (matchedOutput == null) adapter.Dispose();
        }
        if (matchedAdapter == null || matchedOutput == null)
            throw new InvalidOperationException($"DXGI 找不到显示器 {monitor.Name} 的输出");

        try
        {
            Result devHr = D3D11.D3D11CreateDevice(matchedAdapter, DriverType.Unknown,
                DeviceCreationFlags.BgraSupport, levels,
                out ID3D11Device dev, out ID3D11DeviceContext ctx);
            if (devHr.Failure || dev == null || ctx == null)
                throw new InvalidOperationException($"D3D11CreateDevice(adapter) 失败 0x{devHr.Code:X8}");
            _device = dev;
            _context = ctx;
            using var output1 = matchedOutput.QueryInterface<IDXGIOutput1>();
            _dup = output1.DuplicateOutput(_device);
        }
        finally
        {
            matchedOutput.Dispose();
            matchedAdapter.Dispose();
        }

        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "DxgiDupCapture" };
        _thread.Start();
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
                Monitor.Wait(_gate, Math.Min(left, 50));
            }
            return _readySlot >= 0 || _readingSlot >= 0;
        }
    }

    public ReadOnlySpan<byte> Capture()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(DxgiDupScreenCapture));
        lock (_gate)
        {
            if (_readySlot < 0 && _readingSlot < 0)
            {
                long until = Environment.TickCount64 + 800;
                while (!_disposed && _readySlot < 0 && _readingSlot < 0)
                {
                    int left = (int)(until - Environment.TickCount64);
                    if (left <= 0) break;
                    Monitor.Wait(_gate, Math.Min(left, 50));
                }
            }

            if (_readySlot >= 0)
            {
                _readingSlot = _readySlot;
                _readySlot = -1;
            }

            int slot = _readingSlot;
            if (slot < 0)
            {
                if (_hasFrame) slot = 0;
                else throw new InvalidOperationException("DXGI 复制未收到任何帧");
            }
            if (Volatile.Read(ref _threadDead) != 0 && Environment.TickCount64 - Interlocked.Read(ref _lastFrameTicks) > 1200)
                throw new InvalidOperationException("DXGI 复制线程已停止（显示模式可能已变化）");
            return new ReadOnlySpan<byte>((void*)_slots[slot], FrameBytes);
        }
    }

    private void CaptureLoop()
    {
        try
        {
            while (!Volatile.Read(ref _disposed))
            {
            Result hr = _dup.AcquireNextFrame(100, out _, out IDXGIResource? resource);
            if (hr.Code == Vortice.DXGI.ResultCode.WaitTimeout)
            {
                long n = Interlocked.Increment(ref _timeoutCount);
                if (!_loggedTimeout && n >= 10)
                {
                    _loggedTimeout = true;
                    Log.Info($"[DXGI复制] {_target} 已等待 {n} 次仍无新帧（等待超时）");
                }
                Thread.Sleep(2);
                continue;
            }
            if (hr.Failure || resource == null)
            {
                if (hr.Code == Vortice.DXGI.ResultCode.AccessLost) { Log.Warn($"[DXGI复制] {_target} AccessLost，抓屏线程退出"); break; }
                if (!_warnedError)
                {
                    _warnedError = true;
                    Log.Warn($"[DXGI复制] AcquireNextFrame 失败：0x{hr.Code:X8}");
                }
                Thread.Sleep(20);
                continue;
            }

            try
            {
                using (resource)
                using (var tex = resource.QueryInterface<ID3D11Texture2D>())
                {
                    if (!_loggedFirst)
                    {
                        _loggedFirst = true;
                        Log.Info($"[DXGI复制] {_target} 首帧到达，源纹理 {tex.Description.Width}×{tex.Description.Height}");
                    }
                    int slot = -1;
                    lock (_gate)
                    {
                        // 背压：上一帧还没被主循环取走就别再转换（见 WgcScreenCapture 同处注释）。
                        if (_readySlot >= 0)
                        {
                            slot = -1;
                        }
                        else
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
                    if (slot < 0)
                    {
                        try { _dup.ReleaseFrame(); } catch { /* 忽略 */ }
                        Thread.Sleep(2);
                        continue;
                    }

                    bool ok = false;
                    try
                    {
                        lock (_d3dGate)
                        {
                            if (_disposed) return;
                            EnsureGpuPipeline(tex);
                            // 这里保留整幅 CopyResource：Desktop Duplication 的纹理在 ReleaseFrame 之后
                            // 会被合成器继续复用，直接拿它当 SRV 采样会和下一帧抢同一块显存
                            // （IddCx 虚拟屏上正是这种抢法出过斜纹）。WGC 那条路径的纹理归 WGC 帧对象所有，
                            // 才敢省掉这次拷贝。
                            _context.CopyResource(_inputCopy!, tex);
                            try { _dup.ReleaseFrame(); } catch { /* 忽略 */ }
                            var srv = _device.CreateShaderResourceView(_inputCopy!, null);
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
                            _hasFrame = true;
                            Interlocked.Exchange(ref _lastFrameTicks, Environment.TickCount64);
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
            }
            catch (Exception ex)
            {
                try { _dup.ReleaseFrame(); } catch { /* 忽略 */ }
                if (!_warnedError)
                {
                    _warnedError = true;
                    Log.Warn($"[DXGI复制] 抓帧异常（只记首次）：{ex.Message}");
                }
            }
        }
        }
        catch (Exception ex)
        {
            Log.Warn($"[DXGI复制] 抓屏线程异常退出：{ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _threadDead, 1);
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
                Log.Info($"[DXGI复制] GPU 缩放输出：{_texWidth}×{_texHeight} → {Width}×{Height}");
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

    public void Dispose()
    {
        lock (_d3dGate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try { _thread.Join(600); } catch { /* 忽略 */ }
        lock (_d3dGate)
        {
            try { _dup.Dispose(); } catch { /* 忽略 */ }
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