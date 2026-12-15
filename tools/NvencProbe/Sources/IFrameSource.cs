using NvencProbe.Nvenc;

namespace NvencProbe.Sources;

/// <summary>抓帧/造帧来源：每帧提供一个 GPU 上的 D3D11 纹理，供 NVENC 零拷贝输入。</summary>
internal interface IFrameSource : IDisposable
{
    IntPtr Device { get; }
    IntPtr DeviceContext { get; }
    /// <summary>当前帧的 GPU 默认纹理（ID3D11Texture2D*）。</summary>
    IntPtr Texture2D { get; }
    NvBufferFormat InputFormat { get; }
    int Width { get; }
    int Height { get; }

    /// <summary>推进到下一帧；返回 false 表示无帧可用（如桌面复制超时/退出）。</summary>
    bool NextFrame(uint frameIdx, out string error);
}
