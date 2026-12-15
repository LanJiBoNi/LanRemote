using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace LanRemote.Agent;

internal static class ConsoleSupport
{
	private const int AttachParentProcess = -1;

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool AttachConsole(int processId);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool AllocConsole();

	[DllImport("kernel32.dll")]
	private static extern nint GetConsoleWindow();

	public static void Ensure()
	{
		try
		{
			if (!Console.IsOutputRedirected && GetConsoleWindow() == IntPtr.Zero && (AttachConsole(-1) || AllocConsole()))
			{
				Rebind();
			}
		}
		catch
		{
		}
	}

	private static void Rebind()
	{
		Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
		{
			AutoFlush = true
		});
	}
}
