using System;
using System.Runtime.InteropServices;

namespace LanRemote.Agent;

internal static class ConsoleHider
{
	private const int SW_HIDE = 0;

	[DllImport("kernel32.dll")]
	private static extern nint GetConsoleWindow();

	[DllImport("user32.dll")]
	private static extern bool ShowWindow(nint hWnd, int nCmdShow);

	public static void Hide()
	{
		try
		{
			nint consoleWindow = GetConsoleWindow();
			if (consoleWindow != IntPtr.Zero)
			{
				ShowWindow(consoleWindow, 0);
			}
		}
		catch
		{
		}
	}
}
