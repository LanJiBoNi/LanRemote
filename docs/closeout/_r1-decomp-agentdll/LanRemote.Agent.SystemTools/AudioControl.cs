using System;
using System.Runtime.InteropServices;

namespace LanRemote.Agent.SystemTools;

public static class AudioControl
{
	private enum EDataFlow
	{
		eRender,
		eCapture,
		eAll
	}

	private enum ERole
	{
		eConsole,
		eMultimedia,
		eCommunications
	}

	[ComImport]
	[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	private interface IMMDeviceEnumerator
	{
		int EnumAudioEndpoints(EDataFlow dataFlow, int stateMask, out nint devices);

		int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice device);
	}

	[ComImport]
	[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	private interface IMMDevice
	{
		int Activate(ref Guid iid, uint clsCtx, nint activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
	}

	[ComImport]
	[Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	private interface IAudioEndpointVolume
	{
		int RegisterControlChangeNotify(nint notify);

		int UnregisterControlChangeNotify(nint notify);

		int GetChannelCount(out uint count);

		int SetMasterVolumeLevel(float level, ref Guid context);

		int SetMasterVolumeLevelScalar(float level, ref Guid context);

		int GetMasterVolumeLevel(out float level);

		int GetMasterVolumeLevelScalar(out float level);

		int SetChannelVolumeLevel(uint channel, float level, ref Guid context);

		int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);

		int GetChannelVolumeLevel(uint channel, out float level);

		int GetChannelVolumeLevelScalar(uint channel, out float level);

		int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);

		int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
	}

	private static readonly Guid CLSID_MMDeviceEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");

	private static IAudioEndpointVolume? OpenEndpoint(out string error)
	{
		error = string.Empty;
		object obj = null;
		IMMDevice device = null;
		try
		{
			Type typeFromCLSID = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
			if (typeFromCLSID == null)
			{
				error = "系统未注册 MMDeviceEnumerator";
				return null;
			}
			obj = Activator.CreateInstance(typeFromCLSID);
			int defaultAudioEndpoint = ((IMMDeviceEnumerator)obj).GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out device);
			if (defaultAudioEndpoint != 0 || device == null)
			{
				error = $"找不到默认播放设备（0x{defaultAudioEndpoint:X8}）";
				return null;
			}
			Guid iid = typeof(IAudioEndpointVolume).GUID;
			defaultAudioEndpoint = device.Activate(ref iid, 23u, IntPtr.Zero, out object instance);
			if (defaultAudioEndpoint != 0 || !(instance is IAudioEndpointVolume result))
			{
				error = $"激活音量接口失败（0x{defaultAudioEndpoint:X8}）";
				return null;
			}
			return result;
		}
		catch (Exception ex)
		{
			error = ex.Message;
			return null;
		}
		finally
		{
			if (device != null)
			{
				Marshal.ReleaseComObject(device);
			}
			if (obj != null && Marshal.IsComObject(obj))
			{
				Marshal.ReleaseComObject(obj);
			}
		}
	}

	public static bool SetMute(bool mute, out string detail)
	{
		string error;
		IAudioEndpointVolume audioEndpointVolume = OpenEndpoint(out error);
		if (audioEndpointVolume == null)
		{
			detail = error;
			return false;
		}
		try
		{
			Guid context = Guid.Empty;
			int num = audioEndpointVolume.SetMute(mute, ref context);
			if (num != 0)
			{
				detail = $"SetMute 返回 0x{num:X8}";
				return false;
			}
			detail = (mute ? "系统已静音" : "系统已取消静音");
			return true;
		}
		catch (Exception ex)
		{
			detail = ex.Message;
			return false;
		}
		finally
		{
			Marshal.ReleaseComObject(audioEndpointVolume);
		}
	}

	public static bool TryGetMute(out bool mute)
	{
		mute = false;
		string error;
		IAudioEndpointVolume audioEndpointVolume = OpenEndpoint(out error);
		if (audioEndpointVolume == null)
		{
			return false;
		}
		try
		{
			return audioEndpointVolume.GetMute(out mute) == 0;
		}
		catch
		{
			return false;
		}
		finally
		{
			Marshal.ReleaseComObject(audioEndpointVolume);
		}
	}
}
