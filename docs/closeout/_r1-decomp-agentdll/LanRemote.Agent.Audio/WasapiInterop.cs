using System;
using System.Runtime.InteropServices;

namespace LanRemote.Agent.Audio;

internal static class WasapiInterop
{
	internal enum EDataFlow
	{
		eRender,
		eCapture,
		eAll
	}

	internal enum ERole
	{
		eConsole,
		eMultimedia,
		eCommunications
	}

	public struct WAVEFORMATEX
	{
		public ushort wFormatTag;

		public ushort nChannels;

		public uint nSamplesPerSec;

		public uint nAvgBytesPerSec;

		public ushort nBlockAlign;

		public ushort wBitsPerSample;

		public ushort cbSize;
	}

	[ComImport]
	[Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	internal interface IMMDeviceCollection
	{
		[PreserveSig]
		int GetCount(out int count);

		[PreserveSig]
		int Item(int index, out IMMDevice device);
	}

	[ComImport]
	[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	internal interface IMMDeviceEnumerator
	{
		[PreserveSig]
		int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IMMDeviceCollection collection);

		[PreserveSig]
		int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice device);
	}

	[ComImport]
	[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	internal interface IMMDevice
	{
		[PreserveSig]
		int Activate(ref Guid iid, uint clsCtx, nint activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
	}

	[ComImport]
	[Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	internal interface IAudioClient
	{
		[PreserveSig]
		int Initialize(int shareMode, int streamFlags, long hnsBufferDuration, long hnsPeriod, nint format, ref Guid sessionGuid);

		[PreserveSig]
		int GetBufferSize(out int numFrames);

		[PreserveSig]
		int GetStreamLatency(out long hnsLatency);

		[PreserveSig]
		int GetCurrentPadding(out int paddingFrames);

		[PreserveSig]
		int IsFormatSupported(int shareMode, nint format, out nint closestMatch);

		[PreserveSig]
		int GetMixFormat(out nint format);

		[PreserveSig]
		int GetDevicePeriod(out long hnsDefault, out long hnsMinimum);

		[PreserveSig]
		int Start();

		[PreserveSig]
		int Stop();

		[PreserveSig]
		int Reset();

		[PreserveSig]
		int SetEventHandle(nint eventHandle);

		[PreserveSig]
		int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
	}

	[ComImport]
	[Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	internal interface IAudioCaptureClient
	{
		[PreserveSig]
		int GetBuffer(out nint dataPointer, out int numFrames, out int flags, out long devicePosition, out long qpcPosition);

		[PreserveSig]
		int ReleaseBuffer(int numFrames);

		[PreserveSig]
		int GetNextPacketSize(out int numFrames);
	}

	public static readonly Guid CLSID_MMDeviceEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");

	public static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");

	public static readonly Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317");

	public const int AUDCLNT_SHAREMODE_SHARED = 0;

	public const int AUDCLNT_STREAMFLAGS_LOOPBACK = 131072;

	public const int AUDCLNT_BUFFERFLAGS_SILENT = 1;

	public const ushort WAVE_FORMAT_PCM = 1;

	public const ushort WAVE_FORMAT_IEEE_FLOAT = 3;

	public const ushort WAVE_FORMAT_EXTENSIBLE = 65534;

	public static readonly Guid SUBFORMAT_PCM = new Guid("00000001-0000-0010-8000-00AA00389B71");

	public static readonly Guid SUBFORMAT_IEEE_FLOAT = new Guid("00000003-0000-0010-8000-00AA00389B71");
}
