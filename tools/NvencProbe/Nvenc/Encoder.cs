using System.Runtime.InteropServices;

namespace NvencProbe.Nvenc;

internal sealed class NvEncoder : IDisposable
{
    // Codec / preset / profile GUIDs（nvEncodeAPI.h）
    public static readonly Guid CodecHevc = new(0x790cdc88, 0x4522, 0x4d7b, 0x94, 0x25, 0xbd, 0xa9, 0x97, 0x5f, 0x76, 0x03);
    public static readonly Guid PresetP1 = new(0xfc0a8d3e, 0x45f8, 0x4cf8, 0x80, 0xc7, 0x29, 0x88, 0x71, 0x59, 0x0e, 0xbf);
    public static readonly Guid HevcProfileMain = new(0xb514c39a, 0xb55b, 0x40fa, 0x87, 0x8f, 0xf1, 0x25, 0x3b, 0x4d, 0xfd, 0xec);
    public static readonly Guid HevcProfileFrext = new(0x51ec32b5, 0x1b4c, 0x453c, 0x9c, 0xbd, 0xb6, 0x16, 0xbd, 0x62, 0x13, 0x41);

    private readonly NvencApi _api;
    private IntPtr _encoder;
    private IntPtr _bitstreamBuffer;
    private NvBufferFormat _inputFormat;
    private bool _disposed;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool Is444 { get; private set; }

    public NvEncoder(NvencApi api) => _api = api;

    public static string StatusName(NvStatus st) => st.ToString();

    public NvStatus Open(IntPtr d3d11Device, int width, int height, int fps, bool is444, NvBufferFormat inputFormat,
        int bitrateKbps, int cq, int gopLength, NvMultiPass multiPass)
    {
        Width = width; Height = height; Is444 = is444; _inputFormat = inputFormat;

        var session = new NvOpenEncodeSessionExParams
        {
            version = NvVersion.StructVer(1),
            deviceType = NvDeviceType.DirectX,
            device = d3d11Device,
            reserved = IntPtr.Zero,
            apiVersion = NvVersion.ApiVersion,
            reserved1 = new uint[253],
            reserved2 = new IntPtr[64],
        };

        IntPtr pSession = Marshal.AllocHGlobal(Marshal.SizeOf(session));
        try
        {
            Marshal.StructureToPtr(session, pSession, false);
            var openEx = _api.GetFn<NvencApi.OpenExDelegate>(_api.Functions.nvEncOpenEncodeSessionEx);
            NvStatus st = openEx(pSession, out _encoder);
            if (st != NvStatus.Success) return st;
        }
        finally
        {
            Marshal.FreeHGlobal(pSession);
        }

        return Initialize(width, height, fps, is444, bitrateKbps, cq, gopLength, multiPass);
    }

    private NvStatus Initialize(int width, int height, int fps, bool is444, int bitrateKbps, int cq, int gopLength,
        NvMultiPass multiPass)
    {
        var config = new NvEncConfig
        {
            version = NvVersion.StructVerHi(9),
            profileGuid = is444 ? HevcProfileFrext : HevcProfileMain,
            gopLength = (uint)gopLength,
            frameIntervalP = 1, // IPP，无 B 帧
            monoChromeEncoding = 0,
            frameFieldMode = 1, // FRAME
            mvPrecision = 0,
            codecConfig = new byte[2048],
            reserved = new uint[278],
            reserved2 = new IntPtr[64],
        };

        config.rcParams = new NvEncRcParams
        {
            version = NvVersion.StructVer(1),
            rateControlMode = NvRcMode.Vbr,
            constQp = new NvEncQp { qpInterP = (uint)cq, qpInterB = (uint)cq, qpIntra = (uint)cq },
            averageBitRate = (uint)(bitrateKbps * 1000),
            maxBitRate = (uint)(bitrateKbps * 1000),
            vbvBufferSize = 0,
            vbvInitialDelay = 0,
            // enableAQ:3=1, zeroReorderDelay:9=1, disableIadapt:6=1, disableBadapt:7=1, aqStrength:12..15=4
            packedFlags = (1u << 3) | (1u << 9) | (1u << 6) | (1u << 7) | (4u << 12),
            minQp = default,
            maxQp = default,
            initialRcQp = default,
            temporalLayerIdxMask = 0,
            temporalLayerQp = new byte[8],
            targetQuality = (byte)cq,
            targetQualityLsb = 0,
            lookaheadDepth = 0,
            lowDelayKeyFrameScale = 0,
            qpMapMode = 0,
            multiPass = multiPass,
            alphaLayerBitrateRatio = 0,
            reserved2 = 0,
            lookaheadLevel = 0,
            viewBitrateRatios = new byte[7],
            reserved3 = 0,
            reserved1 = 0,
        };

        // HEVC 子配置（放在联合体偏移 0）
        var hevc = new NvEncConfigHevc
        {
            level = 0, // AUTOSELECT
            tier = 0,
            minCuSize = 0,
            maxCuSize = 0,
            // chromaFormatIDC:9..10（1=420, 3=444）；repeatSPSPPS:7=1
            packedFlags = (uint)((is444 ? 3 : 1) << 9) | (1u << 7),
            idrPeriod = (uint)gopLength,
            intraRefreshPeriod = 0,
            intraRefreshCnt = 0,
            maxNumRefFramesInDpb = 0,
            ltrNumFrames = 0,
            vpsId = 0,
            spsId = 0,
            ppsId = 0,
            sliceMode = 0,
            sliceModeData = 0,
            maxTemporalLayersMinus1 = 0,
            hevcVuiReserved = new byte[112],
            ltrTrustMode = 0,
            useBFramesAsRef = 0,
            numRefL0 = 0,
            numRefL1 = 0,
            tfLevel = 0,
            disableDeblockingFilterIdc = 0,
            outputBitDepth = (uint)NvBitDepth.Bit8,
            inputBitDepth = (uint)NvBitDepth.Bit8,
            numTemporalLayers = 1,
            numViews = 1,
            reserved1 = new uint[208],
            reserved2 = new IntPtr[64],
        };
        Marshal.StructureToPtr(hevc, Marshal.UnsafeAddrOfPinnedArrayElement(config.codecConfig, 0), false);

        var init = new NvEncInitializeParams
        {
            version = NvVersion.StructVerHi(7),
            encodeGuid = CodecHevc,
            presetGuid = PresetP1,
            encodeWidth = (uint)width,
            encodeHeight = (uint)height,
            darWidth = (uint)width,
            darHeight = (uint)height,
            frameRateNum = (uint)fps,
            frameRateDen = 1,
            enableEncodeAsync = 0, // 同步模式
            enablePtd = 1,         // 编码器决定帧类型
            packedFlags = 0,
            privDataSize = 0,
            reserved = 0,
            privData = IntPtr.Zero,
            encodeConfig = IntPtr.Zero,
            maxEncodeWidth = 0,
            maxEncodeHeight = 0,
            maxMeHintCountsPerBlock = new NvMeHintCounts[2],
            tuningInfo = NvTuningInfo.UltraLowLatency,
            bufferFormat = _inputFormat,
            numStateBuffers = 0,
            outputStatsLevel = 0,
            reserved1 = new uint[284],
            reserved2 = new IntPtr[64],
        };

        IntPtr pConfig = Marshal.AllocHGlobal(Marshal.SizeOf(config));
        IntPtr pInit = Marshal.AllocHGlobal(Marshal.SizeOf(init));
        try
        {
            Marshal.StructureToPtr(config, pConfig, false);
            init.encodeConfig = pConfig;
            Marshal.StructureToPtr(init, pInit, false);

            var initFn = _api.GetFn(_api.Functions.nvEncInitializeEncoder);
            return initFn(_encoder, pInit);
        }
        finally
        {
            Marshal.FreeHGlobal(pInit);
            Marshal.FreeHGlobal(pConfig);
        }
    }

    /// <summary>注册 D3D11 纹理为 NVENC 输入资源，返回已注册句柄。</summary>
    public NvStatus RegisterTexture(IntPtr texture2D, out IntPtr registeredResource)
    {
        var reg = new NvEncRegisterResource
        {
            version = NvVersion.StructVer(5),
            resourceType = NvInputResourceType.DirectX,
            width = (uint)Width,
            height = (uint)Height,
            pitch = 0,
            subResourceIndex = 0,
            resourceToRegister = texture2D,
            registeredResource = IntPtr.Zero,
            bufferFormat = _inputFormat,
            bufferUsage = NvBufferUsage.InputImage,
            pInputFencePoint = IntPtr.Zero,
            chromaOffset = new uint[2],
            chromaOffsetIn = new uint[2],
            reserved1 = new uint[244],
            reserved2 = new IntPtr[61],
        };
        IntPtr pReg = Marshal.AllocHGlobal(Marshal.SizeOf(reg));
        try
        {
            Marshal.StructureToPtr(reg, pReg, false);
            var fn = _api.GetFn(_api.Functions.nvEncRegisterResource);
            NvStatus st = fn(_encoder, pReg);
            int off = Marshal.OffsetOf<NvEncRegisterResource>(nameof(reg.registeredResource)).ToInt32();
            registeredResource = st == NvStatus.Success ? Marshal.ReadIntPtr(pReg, off) : IntPtr.Zero;
            return st;
        }
        finally
        {
            Marshal.FreeHGlobal(pReg);
        }
    }

    /// <summary>注销已注册资源（每帧临时注册的 DXGI 纹理用完后调用）。</summary>
    public NvStatus UnregisterResource(IntPtr registered)
    {
        if (registered == IntPtr.Zero) return NvStatus.Success;
        var fn = _api.GetFn(_api.Functions.nvEncUnregisterResource);
        return fn(_encoder, registered);
    }

    /// <summary>创建输出码流缓冲。</summary>
    public NvStatus CreateBitstreamBuffer(out IntPtr buffer)
    {
        var create = new NvEncCreateBitstreamBuffer
        {
            version = NvVersion.StructVer(1),
            size = 0,
            memoryHeap = 0,
            reserved = 0,
            bitstreamBuffer = IntPtr.Zero,
            bitstreamBufferPtr = IntPtr.Zero,
            reserved1 = new uint[58],
            reserved2 = new IntPtr[64],
        };
        IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf(create));
        try
        {
            Marshal.StructureToPtr(create, p, false);
            var fn = _api.GetFn(_api.Functions.nvEncCreateBitstreamBuffer);
            NvStatus st = fn(_encoder, p);
            int off = Marshal.OffsetOf<NvEncCreateBitstreamBuffer>(nameof(create.bitstreamBuffer)).ToInt32();
            buffer = st == NvStatus.Success ? Marshal.ReadIntPtr(p, off) : IntPtr.Zero;
            if (st == NvStatus.Success) _bitstreamBuffer = buffer;
            return st;
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }

    /// <summary>
    /// 编码一帧。返回 NvStatus.Success 表示取到输出；NeedMoreInput 表示本帧暂无输出（继续喂帧）。
    /// </summary>
    public NvStatus EncodeFrame(IntPtr registeredResource, uint frameIdx, bool forceIdr, bool outputSpsPps,
        out byte[] annexB, out NvPicType picType, out int encodedBytes)
    {
        annexB = Array.Empty<byte>();
        picType = NvPicType.Unknown;
        encodedBytes = 0;

        var map = new NvEncMapInputResource
        {
            version = NvVersion.StructVer(4),
            subResourceIndex = 0,
            inputResource = IntPtr.Zero,
            registeredResource = registeredResource,
            mappedResource = IntPtr.Zero,
            mappedBufferFmt = _inputFormat,
            reserved1 = new uint[251],
            reserved2 = new IntPtr[63],
        };
        IntPtr pMap = Marshal.AllocHGlobal(Marshal.SizeOf(map));
        IntPtr pPic = IntPtr.Zero;
        IntPtr pLock = IntPtr.Zero;
        try
        {
            Marshal.StructureToPtr(map, pMap, false);
            var mapFn = _api.GetFn(_api.Functions.nvEncMapInputResource);
            NvStatus st = mapFn(_encoder, pMap);
            if (st != NvStatus.Success) return st;
            IntPtr mappedInput = Marshal.ReadIntPtr(pMap, Marshal.OffsetOf<NvEncMapInputResource>(nameof(map.mappedResource)).ToInt32());

            var flags = NvPicFlags.None;
            if (forceIdr) flags |= NvPicFlags.ForceIdr;
            if (outputSpsPps) flags |= NvPicFlags.OutputSpsPps;

            var pic = new NvEncPicParams
            {
                version = NvVersion.StructVerHi(7),
                inputWidth = (uint)Width,
                inputHeight = (uint)Height,
                inputPitch = 0,
                encodePicFlags = flags,
                frameIdx = frameIdx,
                inputTimeStamp = frameIdx,
                inputDuration = 1,
                inputBuffer = mappedInput,
                outputBitstream = _bitstreamBuffer,
                completionEvent = IntPtr.Zero,
                bufferFmt = _inputFormat,
                pictureStruct = NvPicStruct.Frame,
                pictureType = NvPicType.Unknown,
                codecPicParams = new byte[2048],
                meHintCountsPerBlock = new NvMeHintCounts[2],
                meExternalHints = IntPtr.Zero,
                reserved2 = new uint[7],
                reserved5 = new IntPtr[2],
                qpDeltaMap = IntPtr.Zero,
                qpDeltaMapSize = 0,
                reservedBitFields = 0,
                meHintRefPicDist = new ushort[2],
                diffPicNumHint = 0,
                alphaBuffer = IntPtr.Zero,
                meExternalSbHints = IntPtr.Zero,
                meSbHintsCount = 0,
                stateBufferIdx = 0,
                outputReconBuffer = IntPtr.Zero,
                reserved3 = new uint[284],
                reserved6 = new IntPtr[57],
            };
            pPic = Marshal.AllocHGlobal(Marshal.SizeOf(pic));
            Marshal.StructureToPtr(pic, pPic, false);

            var encFn = _api.GetFn(_api.Functions.nvEncEncodePicture);
            st = encFn(_encoder, pPic);
            if (st == NvStatus.NeedMoreInput)
                return st;
            if (st != NvStatus.Success)
                return st;

            var lk = new NvEncLockBitstream
            {
                version = NvVersion.StructVerHi(2),
                packedFlags = 0, // doNotWait=0，阻塞等待
                outputBitstream = _bitstreamBuffer,
                sliceOffsets = IntPtr.Zero,
                frameIdx = 0,
                hwEncodeStatus = 0,
                numSlices = 0,
                bitstreamSizeInBytes = 0,
                outputTimeStamp = 0,
                outputDuration = 0,
                bitstreamBufferPtr = IntPtr.Zero,
                pictureType = NvPicType.Unknown,
                pictureStruct = NvPicStruct.Frame,
                reserved1 = new uint[219],
                reserved2 = new IntPtr[63],
                reservedInternal = new uint[8],
            };
            pLock = Marshal.AllocHGlobal(Marshal.SizeOf(lk));
            Marshal.StructureToPtr(lk, pLock, false);

            var lockFn = _api.GetFn(_api.Functions.nvEncLockBitstream);
            st = lockFn(_encoder, pLock);
            if (st != NvStatus.Success) return st;

            lk = Marshal.PtrToStructure<NvEncLockBitstream>(pLock);
            encodedBytes = (int)lk.bitstreamSizeInBytes;
            picType = lk.pictureType;
            if (encodedBytes > 0 && lk.bitstreamBufferPtr != IntPtr.Zero)
            {
                annexB = new byte[encodedBytes];
                Marshal.Copy(lk.bitstreamBufferPtr, annexB, 0, encodedBytes);
                annexB = EnsureAnnexBStartCode(annexB);
            }

            var unlockFn = _api.GetFn(_api.Functions.nvEncUnlockBitstream);
            unlockFn(_encoder, _bitstreamBuffer);
            return NvStatus.Success;
        }
        finally
        {
            if (pLock != IntPtr.Zero) Marshal.FreeHGlobal(pLock);
            if (pPic != IntPtr.Zero) Marshal.FreeHGlobal(pPic);
            Marshal.FreeHGlobal(pMap);
        }
    }

    /// <summary>
    /// 冲刷内部缓存。同步模式下每帧已即时 Lock/Unlock 取回输出，无内部队列残留；
    /// 这里不发送 EOS（实测 NVENC 在本探针的同步/无 B 帧配置下，EOS 后的锁缓冲会阻塞），
    /// 直接返回。编码器资源在 Dispose 中销毁。
    /// </summary>
    public NvStatus Flush(out byte[] annexB, out int encodedBytes)
    {
        annexB = Array.Empty<byte>();
        encodedBytes = 0;
        return NvStatus.Success;
    }

    /// <summary>若码流首字节不是 00 00 00 01 起始码，在前面补齐。</summary>
    internal static byte[] EnsureAnnexBStartCode(byte[] bytes)
    {
        if (bytes.Length >= 4 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0 && (bytes[3] == 1 || bytes[3] == 3))
            return bytes;
        var with = new byte[bytes.Length + 4];
        with[0] = 0; with[1] = 0; with[2] = 0; with[3] = 1;
        Buffer.BlockCopy(bytes, 0, with, 4, bytes.Length);
        return with;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_bitstreamBuffer != IntPtr.Zero && _encoder != IntPtr.Zero)
        {
            var destroyBuf = _api.GetFn(_api.Functions.nvEncDestroyBitstreamBuffer);
            destroyBuf(_encoder, _bitstreamBuffer);
        }
        if (_encoder != IntPtr.Zero)
        {
            var destroy = _api.GetFn(_api.Functions.nvEncDestroyEncoder);
            destroy(_encoder, IntPtr.Zero);
        }
        if (_api.DllHandle != IntPtr.Zero)
            NvencApi.FreeLibraryPublic(_api.DllHandle);
    }
}
