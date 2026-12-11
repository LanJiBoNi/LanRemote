using System.Diagnostics;
using System.IO;
using System.Text;

namespace LanRemote.Client;

/// <summary>
/// 控制端自更新：把从被控端拉下来的新包换掉自己，然后按原参数重新拉起来。
///
/// 和 <see cref="LanRemote.Agent.SelfUpdater"/> 是一对：被控端换自己时要在"控制台 / 服务"
/// 两种形态之间区别对待，控制端简单得多——它就是一个前台进程，杀掉自己就没人占文件了。
/// 但两件事必须自己做，否则"自己完成"就是假的：
///   1. 换之前先确认目录可写、包是完整的（不然退出就再也起不来了）；
///   2. 换之后要有看门狗：新版本没起来就把备份还原回去，别把人的控制端换成一块砖。
/// </summary>
public static class ClientUpdater
{
    /// <summary>能不能换（包在、目录可写、脚本能写），不能就直接给人话原因。</summary>
    public static bool TryBegin(string packagePath, out string detail)
    {
        string? current = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(current) || !File.Exists(current))
        {
            detail = "拿不到自己的程序路径";
            return false;
        }

        current = Path.GetFullPath(current);
        if (!current.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            detail = "当前不是以 exe 方式运行（可能挂着调试器），不自动替换";
            return false;
        }

        packagePath = Path.GetFullPath(packagePath);
        if (!File.Exists(packagePath))
        {
            detail = $"更新包不见了：{packagePath}";
            return false;
        }

        long size = new FileInfo(packagePath).Length;
        if (size < 1_000_000)
        {
            detail = $"更新包不完整（{size} 字节）";
            return false;
        }

        if (string.Equals(packagePath, current, StringComparison.OrdinalIgnoreCase))
        {
            detail = "更新包就是正在运行的这个文件，不需要替换";
            return false;
        }

        string dir = Path.GetDirectoryName(current) ?? ".";
        try
        {
            // 目录不可写的话，脚本复制到一半失败，控制端就再也起不来了——先探一下
            string probe = Path.Combine(dir, $".lanremote_write_{Environment.ProcessId}.tmp");
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
        }
        catch (Exception ex)
        {
            detail = $"程序目录不可写（{dir}）：{ex.Message}";
            return false;
        }

        string backup = current + ".bak";
        string script = Path.Combine(Path.GetTempPath(), $"lanremote_selfupdate_{Environment.ProcessId}.ps1");

        try
        {
            // 带 BOM 的 UTF-8：PowerShell 5.1 不带 BOM 会按 ANSI 读，中文路径就废了
            File.WriteAllText(script, BuildScript(current, packagePath, backup), new UTF8Encoding(true));
        }
        catch (Exception ex)
        {
            detail = $"写更新脚本失败：{ex.Message}";
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = dir,
            });
        }
        catch (Exception ex)
        {
            detail = $"启动更新脚本失败：{ex.Message}";
            return false;
        }

        detail = $"正在用 {Path.GetFileName(packagePath)}（{size / 1024 / 1024} MB）替换本机控制端";
        return true;
    }

    private static string Quoted(string value) => "'" + value.Replace("'", "''") + "'";

    private static string BuildScript(string target, string source, string backup)
    {
        // 原样把启动参数带回去：连接串、--no-autoconnect、帧率这些少一个，
        // 更新完的控制端就和更新前不是同一个行为了
        var args = Environment.GetCommandLineArgs().Skip(1).ToList();
        string argList = string.Join(", ", args.Select(a => Quoted(a)));
        int oldPid = Environment.ProcessId;
        string procName = Path.GetFileNameWithoutExtension(target);
        string logPath = Path.Combine(Path.GetDirectoryName(target) ?? ".", "update-client.log");

        return $$"""
$ErrorActionPreference = 'Continue'
$target = {{Quoted(target)}}
$source = {{Quoted(source)}}
$backup = {{Quoted(backup)}}
$args_  = @({{argList}})
$oldPid = {{oldPid}}
$proc   = {{Quoted(procName)}}
$log    = {{Quoted(logPath)}}

function W([string]$m) {
    try { "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $m" | Out-File -LiteralPath $log -Append -Encoding utf8 } catch { }
}

W "=== 控制端自更新开始：目标=$target 来源=$source pid=$oldPid"

# 0. 等老进程真的退出（WPF 关窗口要一点时间），最多 30 秒
for ($i = 0; $i -lt 120; $i++) {
    if (-not (Get-Process -Id $oldPid -ErrorAction SilentlyContinue)) { break }
    Start-Sleep -Milliseconds 250
}
W "老进程已退出"

# 1. 备份 → 覆盖（同一个路径，防火墙与快捷方式都不受影响）
$replaced = $false
for ($i = 0; $i -lt 15; $i++) {
    try {
        if (Test-Path -LiteralPath $target) {
            Copy-Item -LiteralPath $target -Destination $backup -Force -ErrorAction SilentlyContinue
        }
        Copy-Item -LiteralPath $source -Destination $target -Force -ErrorAction Stop
        $replaced = $true
        break
    } catch {
        W "第 $($i + 1) 次覆盖失败：$($_.Exception.Message)"
        Start-Sleep -Milliseconds 400
    }
}

if (-not $replaced) {
    W "覆盖失败，把原程序拉起来"
    Start-Process -FilePath $target -ArgumentList $args_
    Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
    exit 1
}

W "覆盖完成"

# 2. 起回来（原参数）
Start-Process -FilePath $target -ArgumentList $args_
W "已启动新版本"

# 3. 看门狗：8 秒后同路径下还没有进程，就当新版本没起来，回滚
Start-Sleep -Seconds 8
$alive = @(Get-Process -Name $proc -ErrorAction SilentlyContinue | Where-Object {
    try { $_.Path -eq $target } catch { $false }
})

if ($alive.Count -gt 0) {
    W "新版本已在线（pid $($alive[0].Id)）"
    if (Test-Path -LiteralPath $source) { Remove-Item -LiteralPath $source -Force -ErrorAction SilentlyContinue }
} else {
    W "新版本 8 秒内没起来，回滚"
    try {
        if (Test-Path -LiteralPath $backup) {
            Copy-Item -LiteralPath $backup -Destination $target -Force
            W "已还原备份"
        }
    } catch {
        W "还原失败：$($_.Exception.Message)"
    }
    Start-Process -FilePath $target -ArgumentList $args_
}

Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
""";
    }
}