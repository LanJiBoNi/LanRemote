using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using LanRemote.Shared;

namespace LanRemote.Agent.Encoding;

public static class ChildProcessJob
{
	private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
	{
		public long PerProcessUserTimeLimit;

		public long PerJobUserTimeLimit;

		public uint LimitFlags;

		public nuint MinimumWorkingSetSize;

		public nuint MaximumWorkingSetSize;

		public uint ActiveProcessLimit;

		public nuint Affinity;

		public uint PriorityClass;

		public uint SchedulingClass;
	}

	private struct IO_COUNTERS
	{
		public ulong ReadOperationCount;

		public ulong WriteOperationCount;

		public ulong OtherOperationCount;

		public ulong ReadTransferCount;

		public ulong WriteTransferCount;

		public ulong OtherTransferCount;
	}

	private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
	{
		public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;

		public IO_COUNTERS IoInfo;

		public nuint ProcessMemoryLimit;

		public nuint JobMemoryLimit;

		public nuint PeakProcessMemoryUsed;

		public nuint PeakJobMemoryUsed;
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct PROCESSENTRY32W
	{
		public uint dwSize;

		public uint cntUsage;

		public uint th32ProcessID;

		public nint th32DefaultHeapID;

		public uint th32ModuleID;

		public uint cntThreads;

		public uint th32ParentProcessID;

		public int pcPriClassBase;

		public uint dwFlags;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
		public string szExeFile;
	}

	private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 8192u;

	private const int JobObjectExtendedLimitInformation = 9;

	private const uint TH32CS_SNAPPROCESS = 2u;

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
	private static extern nint CreateJobObject(nint lpJobAttributes, string? lpName);

	[DllImport("kernel32.dll")]
	private static extern bool SetInformationJobObject(nint hJob, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpInfo, uint cbInfoLength);

	[DllImport("kernel32.dll")]
	private static extern bool AssignProcessToJobObject(nint hJob, nint hProcess);

	[DllImport("kernel32.dll")]
	private static extern bool CloseHandle(nint hObject);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool Process32FirstW(nint hSnapshot, ref PROCESSENTRY32W lppe);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool Process32NextW(nint hSnapshot, ref PROCESSENTRY32W lppe);

	public static nint Attach(Process proc)
	{
		nint num = IntPtr.Zero;
		try
		{
			num = CreateJobObject(IntPtr.Zero, null);
			if (num == IntPtr.Zero)
			{
				Log.Warn($"Job Object 创建失败（Win32 {Marshal.GetLastWin32Error()}），子进程只靠显式 Kill 收尸");
				return IntPtr.Zero;
			}
			JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpInfo = default(JOBOBJECT_EXTENDED_LIMIT_INFORMATION);
			lpInfo.BasicLimitInformation.LimitFlags = 8192u;
			if (!SetInformationJobObject(num, 9, ref lpInfo, (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
			{
				Log.Warn($"Job Object 限制设置失败（Win32 {Marshal.GetLastWin32Error()}），退化为显式 Kill");
				CloseHandle(num);
				return IntPtr.Zero;
			}
			if (!AssignProcessToJobObject(num, proc.Handle))
			{
				Log.Warn($"子进程 pid={proc.Id} 绑定 Job 失败（Win32 {Marshal.GetLastWin32Error()}），退化为显式 Kill");
				CloseHandle(num);
				return IntPtr.Zero;
			}
			return num;
		}
		catch (Exception ex)
		{
			Log.Warn("Job Object 绑定异常：" + ex.Message);
			if (num != IntPtr.Zero)
			{
				CloseHandle(num);
			}
			return IntPtr.Zero;
		}
	}

	public static void Release(nint job)
	{
		if (job == IntPtr.Zero)
		{
			return;
		}
		try
		{
			CloseHandle(job);
		}
		catch
		{
		}
	}

	public static int SweepOrphans(string? ffmpegPath = null, IReadOnlyCollection<int>? keepPids = null, int waitMs = 2500)
	{
		int processId = Environment.ProcessId;
		Dictionary<uint, uint> dictionary = ParentMap();
		HashSet<uint> hashSet = new HashSet<uint>(dictionary.Keys);
		string text = null;
		if (!string.IsNullOrWhiteSpace(ffmpegPath))
		{
			try
			{
				text = Path.GetFullPath(ffmpegPath);
			}
			catch
			{
				text = null;
			}
		}
		int num = 0;
		List<string> list = new List<string>();
		Process[] processesByName = Process.GetProcessesByName("ffmpeg");
		foreach (Process process in processesByName)
		{
			try
			{
				int id = process.Id;
				if (keepPids != null && keepPids.Contains(id))
				{
					continue;
				}
				uint value;
				uint num2 = (dictionary.TryGetValue((uint)id, out value) ? value : 0u);
				bool flag = num2 == (uint)processId;
				if (flag)
				{
					goto IL_0141;
				}
				if ((num2 != 0 && hashSet.Contains(num2)) || text == null)
				{
					continue;
				}
				string text2 = null;
				try
				{
					text2 = process.MainModule?.FileName;
				}
				catch
				{
					text2 = null;
				}
				if (text2 == null)
				{
					continue;
				}
				try
				{
					if (!string.Equals(Path.GetFullPath(text2), text, StringComparison.OrdinalIgnoreCase))
					{
						continue;
					}
				}
				catch
				{
					goto end_IL_0055;
				}
				list.Add($"pid={id} 父进程 {num2} 已消失（孤儿）");
				goto IL_0141;
				IL_0141:
				process.Kill(entireProcessTree: true);
				if (!process.WaitForExit(waitMs))
				{
					list.Add($"pid={id} 未在 {waitMs}ms 内退出");
				}
				else
				{
					num++;
					if (flag)
					{
						list.Add($"pid={id}");
					}
				}
				end_IL_0055:;
			}
			catch (Exception ex)
			{
				list.Add($"pid={process.Id} 清理失败：{ex.Message}");
			}
			finally
			{
				process.Dispose();
			}
		}
		if (num > 0)
		{
			Log.Ok($"孤儿清理：回收 {num} 个遗留 ffmpeg（{string.Join(", ", list)}）");
		}
		else if (list.Count > 0)
		{
			Log.Warn("孤儿清理：" + string.Join(", ", list));
		}
		return num;
	}

	private static Dictionary<uint, uint> ParentMap()
	{
		Dictionary<uint, uint> dictionary = new Dictionary<uint, uint>(512);
		nint num = CreateToolhelp32Snapshot(2u, 0u);
		if (num == IntPtr.Zero)
		{
			return dictionary;
		}
		try
		{
			PROCESSENTRY32W pROCESSENTRY32W = default(PROCESSENTRY32W);
			pROCESSENTRY32W.dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>();
			PROCESSENTRY32W lppe = pROCESSENTRY32W;
			if (!Process32FirstW(num, ref lppe))
			{
				return dictionary;
			}
			do
			{
				dictionary[lppe.th32ProcessID] = lppe.th32ParentProcessID;
			}
			while (Process32NextW(num, ref lppe));
		}
		catch
		{
		}
		finally
		{
			CloseHandle(num);
		}
		return dictionary;
	}
}
