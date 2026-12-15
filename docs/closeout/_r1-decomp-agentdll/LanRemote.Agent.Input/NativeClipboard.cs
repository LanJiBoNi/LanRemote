using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace LanRemote.Agent.Input;

public static class NativeClipboard
{
	private const uint CF_UNICODETEXT = 13u;

	private const uint GMEM_MOVEABLE = 66u;

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool OpenClipboard(nint hWndNewOwner);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool CloseClipboard();

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool EmptyClipboard();

	[DllImport("user32.dll", SetLastError = true)]
	private static extern nint GetClipboardData(uint format);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern nint SetClipboardData(uint format, nint handle);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint GlobalAlloc(uint flags, nuint bytes);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint GlobalLock(nint handle);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool GlobalUnlock(nint handle);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint GlobalFree(nint handle);

	public static string? GetText()
	{
		for (int i = 0; i < 5; i++)
		{
			if (!OpenClipboard(IntPtr.Zero))
			{
				Thread.Sleep(15);
				continue;
			}
			try
			{
				nint clipboardData = GetClipboardData(13u);
				if (clipboardData == IntPtr.Zero)
				{
					return null;
				}
				nint num = GlobalLock(clipboardData);
				if (num == IntPtr.Zero)
				{
					return null;
				}
				try
				{
					return Marshal.PtrToStringUni(num);
				}
				finally
				{
					GlobalUnlock(clipboardData);
				}
			}
			finally
			{
				CloseClipboard();
			}
		}
		return null;
	}

	public static bool SetText(string text)
	{
		if (text == null)
		{
			return false;
		}
		int num = (text.Length + 1) * 2;
		nint num2 = GlobalAlloc(66u, (nuint)num);
		if (num2 == IntPtr.Zero)
		{
			return false;
		}
		nint num3 = GlobalLock(num2);
		if (num3 == IntPtr.Zero)
		{
			GlobalFree(num2);
			return false;
		}
		try
		{
			char[] array = new char[text.Length + 1];
			text.CopyTo(0, array, 0, text.Length);
			array[text.Length] = '\0';
			Marshal.Copy(array, 0, num3, array.Length);
		}
		finally
		{
			GlobalUnlock(num2);
		}
		for (int i = 0; i < 5; i++)
		{
			if (!OpenClipboard(IntPtr.Zero))
			{
				Thread.Sleep(15);
				continue;
			}
			try
			{
				if (!EmptyClipboard())
				{
					return false;
				}
				if (SetClipboardData(13u, num2) == IntPtr.Zero)
				{
					return false;
				}
				return true;
			}
			finally
			{
				CloseClipboard();
			}
		}
		GlobalFree(num2);
		return false;
	}
}
