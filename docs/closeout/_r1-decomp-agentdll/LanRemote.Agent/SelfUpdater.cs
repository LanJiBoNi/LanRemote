using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace LanRemote.Agent;

public static class SelfUpdater
{
	private const string ServiceName = "LanRemoteAgent";

	public static bool TryBegin(AgentOptions options, out string detail)
	{
		string current = Environment.ProcessPath;
		if (string.IsNullOrWhiteSpace(current) || !File.Exists(current))
		{
			detail = "拿不到自己的程序路径（可能不是以单文件方式运行）";
			return false;
		}
		current = Path.GetFullPath(current);
		string fullPath = Path.GetFullPath(options.ResolveReceiveDir());
		bool flag = options.Service || options.ServiceWorker;
		string text = null;
		try
		{
			if (Directory.Exists(fullPath))
			{
				text = (from p in Directory.EnumerateFiles(fullPath, "LanRemote.Agent*.exe")
					where !string.Equals(Path.GetFullPath(p), current, StringComparison.OrdinalIgnoreCase)
					select p).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
			}
		}
		catch (Exception ex)
		{
			detail = "读接收目录失败：" + ex.Message;
			return false;
		}
		if (text == null)
		{
			detail = "接收目录里没有新版包：" + fullPath;
			return false;
		}
		long length = new FileInfo(text).Length;
		if (length < 1000000)
		{
			detail = $"更新包不完整（{length} 字节）";
			return false;
		}
		string backup = current + ".bak";
		string text2 = Path.Combine(Path.GetTempPath(), $"lanremote_update_{Environment.ProcessId}.ps1");
		try
		{
			File.WriteAllText(text2, BuildScript(current, text, backup, options, flag), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
		}
		catch (Exception ex2)
		{
			detail = "写更新脚本失败：" + ex2.Message;
			return false;
		}
		try
		{
			Process.Start(new ProcessStartInfo
			{
				FileName = "powershell.exe",
				Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + text2 + "\"",
				UseShellExecute = false,
				CreateNoWindow = true,
				WorkingDirectory = (Path.GetDirectoryName(current) ?? Environment.CurrentDirectory)
			});
		}
		catch (Exception ex3)
		{
			detail = "启动更新脚本失败：" + ex3.Message;
			return false;
		}
		detail = (flag ? $"正在用 {Path.GetFileName(text)}（{length / 1024 / 1024} MB）替换并重启服务" : $"正在用 {Path.GetFileName(text)}（{length / 1024 / 1024} MB）原地替换并重启");
		return true;
	}

	private static string Quoted(string value)
	{
		return "'" + value.Replace("'", "''") + "'";
	}

	private static string BuildScript(string target, string source, string backup, AgentOptions options, bool serviceMode)
	{
		List<string> list = new List<string>
		{
			"--port",
			options.Port.ToString()
		};
		if (!string.IsNullOrWhiteSpace(options.Token))
		{
			list.Add("--token");
			list.Add(options.Token);
		}
		if (!string.IsNullOrWhiteSpace(options.ReceiveDir))
		{
			list.Add("--recv-dir");
			list.Add(options.ReceiveDir);
		}
		if (!string.IsNullOrWhiteSpace(options.DisplayName))
		{
			list.Add("--name");
			list.Add(options.DisplayName);
		}
		if (!string.IsNullOrWhiteSpace(options.LogFile))
		{
			list.Add("--log");
			list.Add(options.LogFile);
		}
		if (!options.AllowMonitorPower)
		{
			list.Add("--no-monitor-power");
		}
		if (!options.AllowMute)
		{
			list.Add("--no-mute");
		}
		if (!options.AllowRemoteQuit)
		{
			list.Add("--no-remote-quit");
		}
		if (!options.ClipboardSync)
		{
			list.Add("--no-clipboard");
		}
		if (!options.Discovery)
		{
			list.Add("--no-discovery");
		}
		if (!string.IsNullOrWhiteSpace(options.FfmpegPath))
		{
			list.Add("--ffmpeg");
			list.Add(options.FfmpegPath);
		}
		if (options.Verbose)
		{
			list.Add("--verbose");
		}
		if (options.MonitorIndex > 0)
		{
			list.Add("--monitor");
			list.Add(options.MonitorIndex.ToString());
		}
		if (options.BitrateKbps > 0)
		{
			list.Add("--bitrate");
			list.Add(options.BitrateKbps.ToString());
		}
		string value = string.Join(", ", list.Select((string a) => Quoted(a)));
		int port = options.Port;
		int processId = Environment.ProcessId;
		string value2 = (serviceMode ? "$true" : "$false");
		string value3 = Path.Combine(Path.GetDirectoryName(target) ?? ".", "update.log");
		return $"$ErrorActionPreference = 'Continue'\n$target  = {Quoted(target)}\n$source  = {Quoted(source)}\n$backup  = {Quoted(backup)}\n$args_   = @({value})\n$port    = {port}\n$oldPid  = {processId}\n$service = {value2}\n$svc     = '{"LanRemoteAgent"}'\n$log     = {Quoted(value3)}\n\nfunction W([string]$m) {{\n    try {{ \"$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $m\" | Out-File -LiteralPath $log -Append -Encoding utf8 }} catch {{ }}\n}}\n\nW \"=== 自更新开始：service=$service 目标=$target 来源=$source\"\n\n# 0. 先给自己留后路：如果本脚本被服务进程树一起带走（2026-12-11 00:51 事故），\n#    下面这个一次性计划任务会在 3 分钟后无条件把服务拉起来，\n#    再也不会出现\"服务永久 STOPPED、只能人工点 UAC\"的局面。\n$rescue = 'LanRemoteRescue'\ntry {{\n    $at = (Get-Date).AddMinutes(3).ToString('HH:mm')\n    & schtasks.exe /Create /TN $rescue /TR \"sc.exe start $svc\" /SC ONCE /ST $at /RU SYSTEM /RL HIGHEST /F 2>&1 | Out-Null\n    W \"已登记救援任务 $rescue（$at 触发）\"\n}} catch {{\n    W \"登记救援任务失败：$($_.Exception.Message)\"\n}}\n\n# 0. 控制台模式：先让老进程死透，否则文件锁不放\nfunction Stop-Agent {{\n    if ($service) {{\n        & sc.exe stop $svc | Out-Null\n        W \"已请求停止服务 $svc\"\n    }} else {{\n        Stop-Process -Id $oldPid -Force -ErrorAction SilentlyContinue\n        W \"已结束老进程 $oldPid\"\n    }}\n\n    # 等所有同名进程消失：服务模式下 worker 和宿主都叫这个名，少等一个就复制失败\n    for ($i = 0; $i -lt 150; $i++) {{\n        $alive = @(Get-Process -Name 'LanRemote.Agent' -ErrorAction SilentlyContinue)\n        if ($alive.Count -eq 0) {{ break }}\n        Start-Sleep -Milliseconds 200\n    }}\n    W \"进程占用已清空\"\n}}\n\nfunction Start-Agent {{\n    if ($service) {{\n        & sc.exe start $svc | Out-Null\n        W \"已请求启动服务 $svc\"\n    }} else {{\n        Start-Process -FilePath $target -ArgumentList $args_ -WindowStyle Minimized\n        W \"已用原参数启动新实例\"\n    }}\n}}\n\nStop-Agent\n\n# 1. 备份 → 覆盖（同一个路径，防火墙规则继续有效）；占用没立刻释放就重试\n$replaced = $false\nfor ($i = 0; $i -lt 15; $i++) {{\n    try {{\n        if (Test-Path -LiteralPath $target) {{\n            Copy-Item -LiteralPath $target -Destination $backup -Force -ErrorAction SilentlyContinue\n        }}\n        Copy-Item -LiteralPath $source -Destination $target -Force -ErrorAction Stop\n        $replaced = $true\n        break\n    }} catch {{\n        W \"第 $($i + 1) 次覆盖失败：$($_.Exception.Message)\"\n        Start-Sleep -Milliseconds 400\n    }}\n}}\n\nif (-not $replaced) {{\n    W \"覆盖失败，保持原程序不动\"\n    Start-Agent\n    Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue\n    exit 1\n}}\n\n$newSize = (Get-Item -LiteralPath $target).Length\nW \"覆盖完成，新文件 $newSize 字节\"\n\n# 2. 起回来\nStart-Agent\n\n# 3. 看门狗：10 秒内端口连不上就回滚\n$ok = $false\nfor ($i = 0; $i -lt 15; $i++) {{\n    Start-Sleep -Milliseconds 700\n    try {{\n        $c = New-Object Net.Sockets.TcpClient\n        $c.Connect('127.0.0.1', $port)\n        $c.Close()\n        $ok = $true\n        break\n    }} catch {{\n        $ok = $false\n    }}\n}}\n\nif ($ok) {{\n    W \"新版本已在线（端口 $port 可连）\"\n}} else {{\n    W \"新版本 10 秒内没起来，回滚\"\n    Stop-Agent\n    if (Test-Path -LiteralPath $backup) {{\n        Copy-Item -LiteralPath $backup -Destination $target -Force -ErrorAction SilentlyContinue\n        W \"已还原备份\"\n    }}\n    Start-Agent\n}}\n\n# 4. 成功后把换下来的旧包清掉，避免下次又挑到过期包\nif ($ok -and (Test-Path -LiteralPath $source)) {{\n    try {{ Remove-Item -LiteralPath $source -Force -ErrorAction SilentlyContinue }} catch {{ }}\n}}\n\n# 5. 只有确认新版本在线才撤掉救援任务；失败/回滚时留着它兜底\nif ($ok) {{\n    try {{ & schtasks.exe /Delete /TN $rescue /F 2>&1 | Out-Null; W \"已撤销救援任务\" }} catch {{ }}\n}}\n\nRemove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue";
	}
}
