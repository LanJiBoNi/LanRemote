namespace NvencProbe.Nvenc;

/// <summary>NVENC 调用返回状态码（对应 nvEncodeAPI.h NVENCSTATUS）。</summary>
internal enum NvStatus : uint
{
    Success = 0,
    NoEncodeDevice = 1,
    UnsupportedDevice = 2,
    InvalidEncoderDevice = 3,
    InvalidDevice = 4,
    DeviceNotExist = 5,
    InvalidPtr = 6,
    InvalidEvent = 7,
    InvalidParam = 8,
    InvalidCall = 9,
    OutOfMemory = 10,
    EncoderNotInitialized = 11,
    UnsupportedParam = 12,
    LockBusy = 13,
    NotEnoughBuffer = 14,
    InvalidVersion = 15,
    MapFailed = 16,
    NeedMoreInput = 17,
    EncoderBusy = 18,
    EventNotRegistered = 19,
    Generic = 20,
    IncompatibleClientKey = 21,
    Unimplemented = 22,
    ResourceRegisterFailed = 23,
    ResourceNotRegistered = 24,
    ResourceNotMapped = 25,
    NeedMoreOutput = 26,
}

internal enum NvDeviceType : uint
{
    DirectX = 0,
    Cuda = 1,
    OpenGL = 2,
}

internal enum NvInputResourceType : uint
{
    DirectX = 0,
    CudaDevicePtr = 1,
    CudaArray = 2,
    OpenGLTex = 3,
}

internal enum NvBufferUsage : uint
{
    InputImage = 0,
    OutputRecon = 4,
}

internal enum NvBufferFormat : uint
{
    Undefined = 0x00000000,
    Nv12 = 0x00000001,
    Yv12 = 0x00000010,
    Iyuv = 0x00000100,
    Yuv444 = 0x00001000,
    Yuv420_10Bit = 0x00010000,
    Yuv444_10Bit = 0x00100000,
    Argb = 0x01000000,
    Argb10 = 0x02000000,
    Ayuv = 0x04000000,
    Abgr = 0x10000000,
    Abgr10 = 0x20000000,
    U8 = 0x40000000,
    Nv16 = 0x40000001,
    P210 = 0x40000002,
}

internal enum NvRcMode : uint
{
    ConstQp = 0,
    Vbr = 1,
    Cbr = 2,
}

internal enum NvTuningInfo : uint
{
    Undefined = 0,
    HighQuality = 1,
    LowLatency = 2,
    UltraLowLatency = 3,
    Lossless = 4,
    UltraHighQuality = 5,
}

internal enum NvPicStruct : uint
{
    Frame = 1,
}

internal enum NvPicType : uint
{
    P = 0,
    B = 1,
    I = 2,
    Idr = 3,
    Bi = 4,
    Skipped = 5,
    IntraRefresh = 6,
    NonRefP = 7,
    Switch = 8,
    Unknown = 0xFF,
}

[Flags]
internal enum NvPicFlags : uint
{
    None = 0,
    ForceIntra = 0x1,
    ForceIdr = 0x2,
    OutputSpsPps = 0x4,
    Eos = 0x8,
    DisableEncStateAdvance = 0x10,
    OutputReconFrame = 0x20,
}

internal enum NvMultiPass : uint
{
    Disabled = 0,
    TwoPassQuarter = 1,
    TwoPassFull = 2,
}

internal enum NvBitDepth : uint
{
    Invalid = 0,
    Bit8 = 8,
    Bit10 = 10,
}
