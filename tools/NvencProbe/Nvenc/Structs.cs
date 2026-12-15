using System.Runtime.InteropServices;

namespace NvencProbe.Nvenc;

/// <summary>
/// NVENC 结构体版本号打包。严格对照 nvEncodeAPI.h：
/// <code>
/// #define NVENCAPI_VERSION (MAJOR | (MINOR &lt;&lt; 24))
/// #define NVENCAPI_STRUCT_VERSION(ver) (NVENCAPI_VERSION | ((ver)&lt;&lt;16) | (0x7 &lt;&lt; 28))
/// </code>
/// 部分结构体（CONFIG/INIT/PIC/LOCK/RECONFIGURE/PRESET）额外 OR 上 (1u&lt;&lt;31)。
/// </summary>
internal static class NvVersion
{
    public const uint Major = 13;
    public const uint Minor = 1;
    public const uint ApiVersion = Major | (Minor << 24); // 0x0100000D

    public static uint StructVer(int ver) => ApiVersion | ((uint)ver << 16) | (0x7u << 28);

    /// <summary>带最高位（1u&lt;&lt;31）的结构体版本。</summary>
    public static uint StructVerHi(int ver) => StructVer(ver) | 0x80000000u;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NvEncQp
{
    public uint qpInterP;
    public uint qpInterB;
    public uint qpIntra;
}

/// <summary>NV_ENC_RC_PARAMS</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvEncRcParams
{
    public uint version;
    public NvRcMode rateControlMode;
    public NvEncQp constQp;
    public uint averageBitRate;
    public uint maxBitRate;
    public uint vbvBufferSize;
    public uint vbvInitialDelay;

    // 位域打包：enableMinQP:0, enableMaxQP:1, enableInitialRCQP:2, enableAQ:3,
    // reservedBitField1:4, enableLookahead:5, disableIadapt:6, disableBadapt:7,
    // enableTemporalAQ:8, zeroReorderDelay:9, enableNonRefP:10, strictGOPTarget:11,
    // aqStrength:12..15, enableExtLookahead:16, reservedBitFields:17..31
    public uint packedFlags;

    public NvEncQp minQp;
    public NvEncQp maxQp;
    public NvEncQp initialRcQp;
    public uint temporalLayerIdxMask;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public byte[] temporalLayerQp;
    public byte targetQuality;
    public byte targetQualityLsb;
    public ushort lookaheadDepth;
    public byte lowDelayKeyFrameScale;
    public sbyte yDcQpIndexOffset;
    public sbyte uDcQpIndexOffset;
    public sbyte vDcQpIndexOffset;
    public uint qpMapMode;
    public NvMultiPass multiPass;
    public uint alphaLayerBitrateRatio;
    public sbyte cbQpIndexOffset;
    public sbyte crQpIndexOffset;
    public ushort reserved2;
    public uint lookaheadLevel;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 7)] public byte[] viewBitrateRatios;
    public byte reserved3;
    public uint reserved1;
}

/// <summary>
/// NV_ENC_CONFIG_HEVC，放在 NV_ENC_CONFIG::encodeCodecConfig 联合体偏移 0 处。
/// hevcVUIParameters 按 NV_ENC_CONFIG_H264_VUI_PARAMETERS（28 个 u32 = 112 字节）保留。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvEncConfigHevc
{
    public uint level;
    public uint tier;
    public uint minCuSize;
    public uint maxCuSize;

    // 位域打包：useConstrainedIntraPred:0, disableDeblockAcrossSliceBoundary:1,
    // outputBufferingPeriodSEI:2, outputPictureTimingSEI:3, outputAUD:4, enableLTR:5,
    // disableSPSPPS:6, repeatSPSPPS:7, enableIntraRefresh:8, chromaFormatIDC:9..10,
    // reserved3:11..13, enableFillerDataInsertion:14, enableConstrainedEncoding:15,
    // enableAlphaLayerEncoding:16, singleSliceIntraRefresh:17, outputRecoveryPointSEI:18,
    // outputTimeCodeSEI:19, enableTemporalSVC:20, enableMVHEVC:21,
    // outputHevc3DReferenceDisplayInfo:22, outputMaxCll:23, outputMasteringDisplay:24,
    // reserved0:25, enableRefPicListModification:26, reserved:27..31
    public uint packedFlags;

    public uint idrPeriod;
    public uint intraRefreshPeriod;
    public uint intraRefreshCnt;
    public uint maxNumRefFramesInDpb;
    public uint ltrNumFrames;
    public uint vpsId;
    public uint spsId;
    public uint ppsId;
    public uint sliceMode;
    public uint sliceModeData;
    public uint maxTemporalLayersMinus1;

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 112)] public byte[] hevcVuiReserved;

    public uint ltrTrustMode;
    public uint useBFramesAsRef;
    public uint numRefL0;
    public uint numRefL1;
    public uint tfLevel;
    public uint disableDeblockingFilterIdc;
    public uint outputBitDepth;
    public uint inputBitDepth;
    public uint numTemporalLayers;
    public uint numViews;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 208)] public uint[] reserved1;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)] public IntPtr[] reserved2;
}

/// <summary>NV_ENC_CONFIG</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvEncConfig
{
    public uint version;
    public Guid profileGuid;
    public uint gopLength;
    public int frameIntervalP;
    public uint monoChromeEncoding;
    public uint frameFieldMode;
    public uint mvPrecision;
    public NvEncRcParams rcParams;
    // NV_ENC_CODEC_CONFIG 联合体（H264/HEVC/AV1/MEONLY/保留），整体留足空间。
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2048)] public byte[] codecConfig;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 278)] public uint[] reserved;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)] public IntPtr[] reserved2;
}

/// <summary>NV_ENC_EXTERNAL_ME_HINT_COUNTS_PER_BLOCKTYPE（嵌入 INIT/PIC 参数）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvMeHintCounts
{
    public uint packed;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)] public uint[] reserved1;
}

/// <summary>NV_ENC_INITIALIZE_PARAMS</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvEncInitializeParams
{
    public uint version;
    public Guid encodeGuid;
    public Guid presetGuid;
    public uint encodeWidth;
    public uint encodeHeight;
    public uint darWidth;
    public uint darHeight;
    public uint frameRateNum;
    public uint frameRateDen;
    public uint enableEncodeAsync;
    public uint enablePtd;

    // 位域：reportSliceOffsets:0, enableSubFrameWrite:1, enableExternalMEHints:2,
    // enableMEOnlyMode:3, enableWeightedPrediction:4, splitEncodeMode:5..8,
    // enableOutputInVidmem:9, enableReconFrameOutput:10, enableOutputStats:11,
    // enableUniDirectionalB:12, reservedBitFields:13..31
    public uint packedFlags;

    public uint privDataSize;
    public uint reserved;
    public IntPtr privData;
    public IntPtr encodeConfig;
    public uint maxEncodeWidth;
    public uint maxEncodeHeight;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)] public NvMeHintCounts[] maxMeHintCountsPerBlock;
    public NvTuningInfo tuningInfo;
    public NvBufferFormat bufferFormat;
    public uint numStateBuffers;
    public uint outputStatsLevel;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 284)] public uint[] reserved1;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)] public IntPtr[] reserved2;
}

/// <summary>NV_ENC_REGISTER_RESOURCE</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvEncRegisterResource
{
    public uint version;
    public NvInputResourceType resourceType;
    public uint width;
    public uint height;
    public uint pitch;
    public uint subResourceIndex;
    public IntPtr resourceToRegister;
    public IntPtr registeredResource;
    public NvBufferFormat bufferFormat;
    public NvBufferUsage bufferUsage;
    public IntPtr pInputFencePoint;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)] public uint[] chromaOffset;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)] public uint[] chromaOffsetIn;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 244)] public uint[] reserved1;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 61)] public IntPtr[] reserved2;
}

/// <summary>NV_ENC_MAP_INPUT_RESOURCE</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvEncMapInputResource
{
    public uint version;
    public uint subResourceIndex;
    public IntPtr inputResource;
    public IntPtr registeredResource;
    public IntPtr mappedResource;
    public NvBufferFormat mappedBufferFmt;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 251)] public uint[] reserved1;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 63)] public IntPtr[] reserved2;
}

/// <summary>NV_ENC_PIC_PARAMS</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvEncPicParams
{
    public uint version;
    public uint inputWidth;
    public uint inputHeight;
    public uint inputPitch;
    public NvPicFlags encodePicFlags;
    public uint frameIdx;
    public ulong inputTimeStamp;
    public ulong inputDuration;
    public IntPtr inputBuffer;
    public IntPtr outputBitstream;
    public IntPtr completionEvent;
    public NvBufferFormat bufferFmt;
    public NvPicStruct pictureStruct;
    public NvPicType pictureType;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2048)] public byte[] codecPicParams;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)] public NvMeHintCounts[] meHintCountsPerBlock;
    public IntPtr meExternalHints;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 7)] public uint[] reserved2;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)] public IntPtr[] reserved5;
    public IntPtr qpDeltaMap;
    public uint qpDeltaMapSize;
    public uint reservedBitFields;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)] public ushort[] meHintRefPicDist;
    public int diffPicNumHint;
    public IntPtr alphaBuffer;
    public IntPtr meExternalSbHints;
    public uint meSbHintsCount;
    public uint stateBufferIdx;
    public IntPtr outputReconBuffer;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 284)] public uint[] reserved3;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 57)] public IntPtr[] reserved6;
}

/// <summary>NV_ENC_LOCK_BITSTREAM</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvEncLockBitstream
{
    public uint version;
    // 位域：doNotWait:0, ltrFrame:1, getRCStats:2, reservedBitFields:3..31
    public uint packedFlags;
    public IntPtr outputBitstream;
    public IntPtr sliceOffsets;
    public uint frameIdx;
    public uint hwEncodeStatus;
    public uint numSlices;
    public uint bitstreamSizeInBytes;
    public ulong outputTimeStamp;
    public ulong outputDuration;
    public IntPtr bitstreamBufferPtr;
    public NvPicType pictureType;
    public NvPicStruct pictureStruct;
    public uint frameAvgQp;
    public uint frameSatd;
    public uint ltrFrameIdx;
    public uint ltrFrameBitmap;
    public uint temporalId;
    public uint intraMbcCount;
    public uint interMbcCount;
    public int averageMvx;
    public int averageMvy;
    public uint alphaLayerSizeInBytes;
    public uint outputStatsPtrSize;
    public uint reserved;
    public IntPtr outputStatsPtr;
    public uint frameIdxDisplay;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 219)] public uint[] reserved1;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 63)] public IntPtr[] reserved2;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public uint[] reservedInternal;
}

/// <summary>NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvOpenEncodeSessionExParams
{
    public uint version;
    public NvDeviceType deviceType;
    public IntPtr device;
    public IntPtr reserved;
    public uint apiVersion;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 253)] public uint[] reserved1;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)] public IntPtr[] reserved2;
}

/// <summary>NV_ENCODE_API_FUNCTION_LIST（顺序与头文件一致，未用槽位保留为 IntPtr）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvEncodeApiFunctionList
{
    public uint version;
    public uint reserved;
    public IntPtr nvEncOpenEncodeSession;
    public IntPtr nvEncGetEncodeGuidCount;
    public IntPtr nvEncGetEncodeProfileGuidCount;
    public IntPtr nvEncGetEncodeProfileGuids;
    public IntPtr nvEncGetEncodeGuids;
    public IntPtr nvEncGetInputFormatCount;
    public IntPtr nvEncGetInputFormats;
    public IntPtr nvEncGetEncodeCaps;
    public IntPtr nvEncGetEncodePresetCount;
    public IntPtr nvEncGetEncodePresetGuids;
    public IntPtr nvEncGetEncodePresetConfig;
    public IntPtr nvEncInitializeEncoder;
    public IntPtr nvEncCreateInputBuffer;
    public IntPtr nvEncDestroyInputBuffer;
    public IntPtr nvEncCreateBitstreamBuffer;
    public IntPtr nvEncDestroyBitstreamBuffer;
    public IntPtr nvEncEncodePicture;
    public IntPtr nvEncLockBitstream;
    public IntPtr nvEncUnlockBitstream;
    public IntPtr nvEncLockInputBuffer;
    public IntPtr nvEncUnlockInputBuffer;
    public IntPtr nvEncGetEncodeStats;
    public IntPtr nvEncGetSequenceParams;
    public IntPtr nvEncRegisterAsyncEvent;
    public IntPtr nvEncUnregisterAsyncEvent;
    public IntPtr nvEncMapInputResource;
    public IntPtr nvEncUnmapInputResource;
    public IntPtr nvEncDestroyEncoder;
    public IntPtr nvEncInvalidateRefFrames;
    public IntPtr nvEncOpenEncodeSessionEx;
    public IntPtr nvEncRegisterResource;
    public IntPtr nvEncUnregisterResource;
    public IntPtr nvEncReconfigureEncoder;
    public IntPtr reserved1;
    public IntPtr nvEncCreateMvBuffer;
    public IntPtr nvEncDestroyMvBuffer;
    public IntPtr nvEncRunMotionEstimationOnly;
    public IntPtr nvEncGetLastErrorString;
    public IntPtr nvEncSetIoCudaStreams;
    public IntPtr nvEncGetEncodePresetConfigEx;
    public IntPtr nvEncGetSequenceParamEx;
    public IntPtr nvEncRestoreEncoderState;
    public IntPtr nvEncLookaheadPicture;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 275)] public IntPtr[] reserved2;
}
