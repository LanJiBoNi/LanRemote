using System.Diagnostics;
using System.Text;
using LanRemote.Agent.Service;

namespace LanRemote.Agent;

/// <summary>
/// 被控端自更新：不靠控制端模拟 Win+R 敲命令，自己把自己换掉。
///
/// 流程（全部由被控端自己完成）：
///   1. 在接收目录里找最新那个 LanRemote.Agent*.exe（就是控制端刚传上来的包）；
///   2. 写一个 update.ps1：停掉自己 → 备份 → 覆盖同一路径 → 用原方式启动 → 自检端口；
///   3. 把脚本丢到后台，自己退出，让出 exe 文件锁；
///   4. 新实例 10 秒内连不上就还原备份再启一次（看门狗）。
///
/// 两种运行形态必须分开处理，这是之前"每次更新都要人点"的根因：
///   · 控制台模式：直接杀进程 → 复制 → Start-Process，够用。
///   · 服务模式：exe 被服务宿主进程常驻占用，光杀进程没用（SCM 还会把它拉回来），
///     必须先 sc stop、等进程真的消失，再复制，最后 sc start。
///     本脚本由 SYSTEM 的 worker 拉起，天生有停启服务的权限，不需要任何 UAC。
///
/// 为什么覆盖"同一个 exe 路径"：Windows 防火墙的放行规则是按路径记的，
/// 换路径就得重新授权，同路径则不弹窗、旧规则继续有效。
/// </summary>
public static class SelfUpdater
{
    /// <summary>与控制端安装服务时用的名字保持一致。</summary>
    private const string ServiceName = "LanRemoteAgent";

    /// <summary>能不能更新（找包、写脚本都成功），失败时给出人话原因。</summary>
    public static bool TryBegin(AgentOptions options, out string detail)
    {
        string? current = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(current) || !File.Exists(current))
        {
            detail = "拿不到自己的程序路径（可能不是以单文件方式运行）";
            return false;
        }

        current = Path.GetFullPath(current);
        string dir = Path.GetFullPath(options.ResolveReceiveDir());
        bool serviceMode = options.Service || options.ServiceWorker;
        string? source = null;

        try
        {
            if (Directory.Exists(dir))
            {
                source = Directory
                    .EnumerateFiles(dir, "LanRemote.Agent*.exe")
                    .Where(p => !string.Equals(Path.GetFullPath(p), current, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
            }
        }
        catch (Exception ex)
        {
            detail = $"读接收目录失败：{ex.Message}";
            return false;
        }

        if (source == null)
        {
            detail = $"接收目录里没有新版包：{dir}";
            return false;
        }

        // 太小一定是传坏了，别拿去覆盖自己
        long size = new FileInfo(source).Length;
        if (size < 1_000_000)
        {
            detail = $"更新包不完整（{size} 字节）";
            return false;
        }

        string backup = current + ".bak";
        string script = Path.Combine(Path.GetTempPath(), $"lanremote_update_{Environment.ProcessId}.ps1");

        try
        {
            // 带 BOM 的 UTF-8：PowerShell 5.1 不带 BOM 会按 ANSI 读，中文路径就废了
            File.WriteAllText(script, BuildScript(current, source, backup, options, serviceMode), new UTF8Encoding(true));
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
                WorkingDirectory = Path.GetDirectoryName(current) ?? Environment.CurrentDirectory,
            });
        }
        catch (Exception ex)
        {
            detail = $"启动更新脚本失败：{ex.Message}";
            return false;
        }

        detail = serviceMode
            ? $"正在用 {Path.GetFileName(source)}（{size / 1024 / 1024} MB）替换并重启服务"
            : $"正在用 {Path.GetFileName(source)}（{size / 1024 / 1024} MB）原地替换并重启";
        return true;
    }

    private static string Quoted(string value) => "'" + value.Replace("'", "''") + "'";

    private static string BuildScript(string target, string source, string backup, AgentOptions options, bool serviceMode)
    {
        // 控制台模式才需要原样把参数带回去；服务模式由 SCM 按注册表里的 ImagePath 拉起，参数不归我们管
        var args = new List<string> { "--port", options.Port.ToString() };
        if (!string.IsNullOrWhiteSpace(options.Token)) { args.Add("--token"); args.Add(options.Token); }
        if (!string.IsNullOrWhiteSpace(options.ReceiveDir)) { args.Add("--recv-dir"); args.Add(options.ReceiveDir!); }
        if (!string.IsNullOrWhiteSpace(options.DisplayName)) { args.Add("--name"); args.Add(options.DisplayName!); }
        if (!string.IsNullOrWhiteSpace(options.LogFile)) { args.Add("--log"); args.Add(options.LogFile!); }
        if (!options.AllowMonitorPower) args.Add("--no-monitor-power");
        if (!options.AllowMute) args.Add("--no-mute");
        if (!options.AllowRemoteQuit) args.Add("--no-remote-quit");
        if (!options.AllowInput) args.Add("--no-input");
        if (!options.AllowFileTransfer) args.Add("--no-file-transfer");
        if (!options.AllowDisplayMode) args.Add("--no-display-mode");
        if (!options.AllowSelfUpdate) args.Add("--no-self-update");
        if (!options.AllowAudio) args.Add("--no-audio");
        // 2026-12-21 现场：以 --no-elevate 起的实例自更新后按原参数重启，参数表里没有 --no-elevate，
        // 新实例一启动就去要 UAC —— 没人点就永远不监听端口，脚本的 10 秒看门狗随即"回滚"，
        // 于是"更新成功"变成"更新又自己退回去了"。当前什么权限就按什么权限重启。
        if (options.NoElevate || !ServiceInstaller.IsElevated) args.Add("--no-elevate");
        if (options.AllowPublicSource) args.Add("--allow-public-source");
        if (!options.ClipboardSync) args.Add("--no-clipboard");
        if (!options.Discovery) args.Add("--no-discovery");

        // 这些当初是怎么启动的就怎么带回去：少带一个，更新完的"新被控端"就和原来的行为不一样
        if (!string.IsNullOrWhiteSpace(options.FfmpegPath)) { args.Add("--ffmpeg"); args.Add(options.FfmpegPath!); }
        if (options.Verbose) args.Add("--verbose");
        if (options.MonitorIndex > 0) { args.Add("--monitor"); args.Add(options.MonitorIndex.ToString()); }
        if (options.BitrateKbps > 0) { args.Add("--bitrate"); args.Add(options.BitrateKbps.ToString()); }

        string argList = string.Join(", ", args.Select(a => Quoted(a)));
        int port = options.Port;
        int oldPid = Environment.ProcessId;
        string serviceFlag = serviceMode ? "$true" : "$false";
        string logPath = Path.Combine(Path.GetDirectoryName(target) ?? ".", "update.log");

        return $$"""
$ErrorActionPreference = 'Continue'
$target  = {{Quoted(target)}}
$source  = {{Quoted(source)}}
$backup  = {{Quoted(backup)}}
$args_   = @({{argList}})
$port    = {{port}}
$oldPid  = {{oldPid}}
$service = {{serviceFlag}}
$svc     = '{{ServiceName}}'
$log     = {{Quoted(logPath)}}

function W([string]$m) {
    try { "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $m" | Out-File -LiteralPath $log -Append -Encoding utf8 } catch { }
}

W "=== 自更新开始：service=$service 目标=$target 来源=$source"

# 0. 先给自己留后路：如果本脚本被服务进程树一起带走（2026-12-11 00:51 事故），
#    下面这个一次性计划任务会在 3 分钟后无条件把服务拉起来，
#    再也不会出现"服务永久 STOPPED、只能人工点 UAC"的局面。
$rescue = 'LanRemoteRescue'
try {
    $at = (Get-Date).AddMinutes(3).ToString('HH:mm')
    & schtasks.exe /Create /TN $rescue /TR "sc.exe start $svc" /SC ONCE /ST $at /RU SYSTEM /RL HIGHEST /F 2>&1 | Out-Null
    W "已登记救援任务 $rescue（$at 触发）"
} catch {
    W "登记救援任务失败：$($_.Exception.Message)"
}

# 0. 控制台模式：先让老进程死透，否则文件锁不放
function Stop-Agent {
    if ($service) {
        & sc.exe stop $svc | Out-Null
        W "已请求停止服务 $svc"
    } else {
        Stop-Process -Id $oldPid -Force -ErrorAction SilentlyContinue
        W "已结束老进程 $oldPid"
    }

    # 等所有同名进程消失：服务模式下 worker 和宿主都叫这个名，少等一个就复制失败
    for ($i = 0; $i -lt 150; $i++) {
        $alive = @(Get-Process -Name 'LanRemote.Agent' -ErrorAction SilentlyContinue)
        if ($alive.Count -eq 0) { break }
        Start-Sleep -Milliseconds 200
    }
    W "进程占用已清空"
}

function Start-Agent {
    if ($service) {
        & sc.exe start $svc | Out-Null
        W "已请求启动服务 $svc"
    } else {
        Start-Process -FilePath $target -ArgumentList $args_ -WindowStyle Minimized
        W "已用原参数启动新实例"
    }
}

Stop-Agent

# 1. 备份 → 覆盖（同一个路径，防火墙规则继续有效）；占用没立刻释放就重试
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
    W "覆盖失败，保持原程序不动"
    Start-Agent
    Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
    exit 1
}

$newSize = (Get-Item -LiteralPath $target).Length
W "覆盖完成，新文件 $newSize 字节"

# 2. 起回来
Start-Agent

# 3. 看门狗：10 秒内端口连不上就回滚
$ok = $false
for ($i = 0; $i -lt 15; $i++) {
    Start-Sleep -Milliseconds 700
    try {
        $c = New-Object Net.Sockets.TcpClient
        $c.Connect('127.0.0.1', $port)
        $c.Close()
        $ok = $true
        break
    } catch {
        $ok = $false
    }
}

if ($ok) {
    W "新版本已在线（端口 $port 可连）"
} else {
    W "新版本 10 秒内没起来，回滚"
    Stop-Agent
    if (Test-Path -LiteralPath $backup) {
        Copy-Item -LiteralPath $backup -Destination $target -Force -ErrorAction SilentlyContinue
        W "已还原备份"
    }
    Start-Agent
}

# 4. 成功后把换下来的旧包清掉，避免下次又挑到过期包
if ($ok -and (Test-Path -LiteralPath $source)) {
    try { Remove-Item -LiteralPath $source -Force -ErrorAction SilentlyContinue } catch { }
}

# 5. 只有确认新版本在线才撤掉救援任务；失败/回滚时留着它兜底
if ($ok) {
    try { & schtasks.exe /Delete /TN $rescue /F 2>&1 | Out-Null; W "已撤销救援任务" } catch { }
}

Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
""";
    }
}