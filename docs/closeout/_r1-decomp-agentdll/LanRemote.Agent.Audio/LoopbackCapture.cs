using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace LanRemote.Agent.Audio;

public sealed class LoopbackCapture : IDisposable
{
	private const uint DEVICE_STATE_ACTIVE = 1u;

	private object? _enumeratorObject;

	private object? _collectionObject;

	private WasapiInterop.IMMDevice? _device;

	private WasapiInterop.IAudioClient? _client;

	private WasapiInterop.IAudioCaptureClient? _capture;

	private nint _mixFormatPtr;

	private WasapiInterop.WAVEFORMATEX _format;

	private bool _isFloat;

	private bool _disposed;

	public bool IsOpen { get; private set; }

	public int Channels => _format.nChannels;

	public int SampleRate => (int)_format.nSamplesPerSec;

	public int BitsPerSample => _format.wBitsPerSample;

	public bool IsFloat => _isFloat;

	public int BlockAlign => _format.nBlockAlign;

	public bool Open(out string error)
	{
		error = string.Empty;
		object obj = null;
		object obj2 = null;
		WasapiInterop.IMMDevice comObject = null;
		WasapiInterop.IAudioClient comObject2 = null;
		WasapiInterop.IAudioCaptureClient comObject3 = null;
		List<string> list = new List<string>();
		try
		{
			Type typeFromCLSID = Type.GetTypeFromCLSID(WasapiInterop.CLSID_MMDeviceEnumerator);
			if (typeFromCLSID == null)
			{
				error = "系统未注册 MMDeviceEnumerator";
				return false;
			}
			obj = Activator.CreateInstance(typeFromCLSID);
			int num = ((WasapiInterop.IMMDeviceEnumerator)obj).EnumAudioEndpoints(WasapiInterop.EDataFlow.eRender, 1u, out WasapiInterop.IMMDeviceCollection collection);
			if (num != 0 || collection == null)
			{
				error = $"枚举渲染端点失败（0x{num:X8}）";
				return false;
			}
			obj2 = collection;
			collection.GetCount(out var count);
			for (int i = 0; i < count; i++)
			{
				WasapiInterop.IMMDevice device = null;
				WasapiInterop.IAudioClient comObject4 = null;
				WasapiInterop.IAudioCaptureClient comObject5 = null;
				nint format = IntPtr.Zero;
				try
				{
					if (collection.Item(i, out device) != 0 || device == null)
					{
						continue;
					}
					Guid iid = WasapiInterop.IID_IAudioClient;
					num = device.Activate(ref iid, 23u, IntPtr.Zero, out object instance);
					if (num != 0 || !(instance is WasapiInterop.IAudioClient audioClient))
					{
						list.Add($"端点 {i} 激活 0x{num:X8}");
						continue;
					}
					comObject4 = audioClient;
					num = comObject4.GetMixFormat(out format);
					if (num != 0 || format == IntPtr.Zero)
					{
						list.Add($"端点 {i} mix 0x{num:X8}");
						if (format != IntPtr.Zero)
						{
							Marshal.FreeCoTaskMem(format);
						}
						continue;
					}
					long hnsBufferDuration = 1000000L;
					Guid sessionGuid = Guid.Empty;
					num = comObject4.Initialize(0, 131072, hnsBufferDuration, 0L, format, ref sessionGuid);
					if (num != 0)
					{
						list.Add($"端点 {i} 初始化 0x{num:X8}");
						Marshal.FreeCoTaskMem(format);
						continue;
					}
					Guid iid2 = WasapiInterop.IID_IAudioCaptureClient;
					num = comObject4.GetService(ref iid2, out object instance2);
					if (num != 0 || !(instance2 is WasapiInterop.IAudioCaptureClient audioCaptureClient))
					{
						list.Add($"端点 {i} 采集服务 0x{num:X8}");
						continue;
					}
					comObject5 = audioCaptureClient;
					num = comObject4.Start();
					if (num != 0)
					{
						list.Add($"端点 {i} 启动 0x{num:X8}");
						continue;
					}
					comObject = device;
					comObject2 = comObject4;
					comObject3 = comObject5;
					_mixFormatPtr = format;
					_format = Marshal.PtrToStructure<WasapiInterop.WAVEFORMATEX>(format);
					_isFloat = DetectFloat(format, _format.wFormatTag);
					break;
				}
				catch (Exception ex)
				{
					list.Add($"端点 {i} 异常：{ex.Message}");
					ReleaseCom(ref comObject5);
					ReleaseCom(ref comObject4);
					ReleaseCom(ref device);
					if (format != IntPtr.Zero)
					{
						Marshal.FreeCoTaskMem(format);
					}
				}
			}
			if (comObject2 == null)
			{
				error = ((list.Count > 0) ? string.Join("; ", list) : "无活动渲染端点");
				return false;
			}
			_enumeratorObject = obj;
			_collectionObject = obj2;
			_device = comObject;
			_client = comObject2;
			_capture = comObject3;
			IsOpen = true;
			return true;
		}
		catch (Exception ex2)
		{
			error = ex2.GetType().Name + ": " + ex2.Message;
			ReleaseCom(ref comObject3);
			ReleaseCom(ref comObject2);
			ReleaseCom(ref comObject);
			if (obj != null && Marshal.IsComObject(obj))
			{
				Marshal.ReleaseComObject(obj);
			}
			return false;
		}
	}

	private static bool DetectFloat(nint formatPtr, ushort tag)
	{
		switch (tag)
		{
		case 3:
			return true;
		default:
			return false;
		case 65534:
			try
			{
				int num = Marshal.SizeOf<WasapiInterop.WAVEFORMATEX>() + 6;
				return Marshal.PtrToStructure<Guid>(formatPtr + num) == WasapiInterop.SUBFORMAT_IEEE_FLOAT;
			}
			catch
			{
				return false;
			}
		}
	}

	public int CopyNextPacket(byte[] dst, out bool silence)
	{
		silence = false;
		if (_capture == null || !IsOpen)
		{
			return 0;
		}
		if (_capture.GetNextPacketSize(out var numFrames) != 0 || numFrames == 0)
		{
			return 0;
		}
		if (_capture.GetBuffer(out var dataPointer, out var numFrames2, out var flags, out var _, out var _) != 0 || numFrames2 == 0)
		{
			return 0;
		}
		try
		{
			silence = (flags & 1) != 0;
			int num = numFrames2 * _format.nBlockAlign;
			if (num > dst.Length)
			{
				num = dst.Length;
			}
			if (num > 0)
			{
				Marshal.Copy(dataPointer, dst, 0, num);
			}
			return num;
		}
		finally
		{
			_capture.ReleaseBuffer(numFrames2);
		}
	}

	private static void ReleaseCom<T>(ref T? comObject) where T : class
	{
		if (comObject != null && Marshal.IsComObject(comObject))
		{
			Marshal.ReleaseComObject(comObject);
		}
		comObject = null;
	}

	public void Dispose()
	{
		if (!_disposed)
		{
			_disposed = true;
			try
			{
				_client?.Stop();
			}
			catch
			{
			}
			ReleaseCom(ref _capture);
			ReleaseCom(ref _client);
			ReleaseCom(ref _device);
			ReleaseCom(ref _collectionObject);
			ReleaseCom(ref _enumeratorObject);
			if (_mixFormatPtr != IntPtr.Zero)
			{
				Marshal.FreeCoTaskMem(_mixFormatPtr);
				_mixFormatPtr = IntPtr.Zero;
			}
			IsOpen = false;
		}
	}
}
