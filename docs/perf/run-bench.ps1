param(
    [bool]$TrueColor = $false,
    [int]$Seconds = 40,
    [string]$Tag = "run",
    [int]$MaxRender = 0,
    [string]$Scaler = "",
    # 场景 A = 回环基准（127.0.0.1，本机自测，本脚本实际执行）；
    # 场景 B = 真机交付（LAN ↔ MENGYAN 23108），本轮只列阈值口径，不连真机、不启动进程。
    [ValidateSet('A', 'B')]
    [string]$Scenario = "A"
)

$ErrorActionPreference = 'Continue'
$root = "D:\Program Files\DouBao\yuankong\LanRemote"
$ffplay = "D:\ProgramFiles\ffmpeg-n7.0-latest-win64-gpl-7.0\ffmpeg-n7.0-latest-win64-gpl-7.0\bin\ffplay.exe"
$agentExe = "$root\src\LanRemote.Client\bin\Release\net8.0-windows\LanRemote.exe"  # 单 exe：同一个程序按 --role 起被控
$clientExe = "$root\src\LanRemote.Client\bin\Release\net8.0-windows\LanRemote.exe"
$clientLog = "$root\src\LanRemote.Client\bin\Release\net8.0-windows\LanRemote.log"
# 被控端原来没有 --log，日志只进 stdout，导致"心跳"桶一直是（无样本）；
# 分段埋点也要从被控端日志取，所以这里显式给一个日志文件。
$agentLogFile = "$outDir\agentlog-$Tag-$stamp.txt"
$outDir = "$root\docs\perf"
$stamp = Get-Date -Format "HHmmss"
$agentOut = "$outDir\agent-$Tag-$stamp.txt"
$resFile = "$outDir\result-$Tag-$stamp.txt"

# ── 分段与阈值口径 ──────────────────────────────────────────────
# 启动段 0–5s：管线建立、首帧/关键帧到达，只观察现象，不判达标。
# 中段 5–30s：观察帧率/收包爬坡与收敛，不判达标。
# 稳态段 30s 之后：达标判定只看这一段。
$seg1End = 5.0
$seg2End = 30.0

function Get-ThresholdText {
    @(
        "=== 阈值口径（场景分开列；达标判定只看稳态段 30s 之后）===",
        "场景 A 回环基准（127.0.0.1，本机自测）：",
        "  稳态段：显示 fps ≥ 目标 fps × 0.9；收包速率(个/s) ≈ 解码帧率(偏差 ≤ 10%)；RTT ≤ 2 ms；在途帧不持续增长；客户端 CPU ≤ 2 核。",
        "  启动段/中段只观察建链爬坡与首帧，不判达标。",
        "场景 B 真机交付（LAN ↔ MENGYAN 23108，人工补采，本轮不连真机）：",
        "  稳态段：显示 fps ≥ 50（目标 60）；RTT ≤ 5 ms；画面延迟 ≤ 150 ms；丢帧率 < 1%；在途帧不持续增长。",
        "  B 场景阈值待真机数据回填校准；脚本侧不新增任何连真机的动作。"
    )
}

# 场景 B：只输出阈值口径，不启动回环或真机进程。
if ($Scenario -eq 'B') {
    Get-ThresholdText | Tee-Object -FilePath $resFile
    Write-Host "场景 B 本轮不执行真机采集；阈值口径已写入 $resFile"
    exit 0
}

Add-Type -Namespace W -Name U -MemberDefinition '[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int cx, int cy, uint f);'

Get-Process LanRemote*,ffplay -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep 1

# 真彩开关写进客户端设置，避免每次手动点
$cfgPath = Join-Path $env:LOCALAPPDATA "LanRemote\client.json"
if (Test-Path $cfgPath) {
    $cfg = Get-Content $cfgPath -Raw | ConvertFrom-Json
    $cfg.TrueColor = $TrueColor
    ($cfg | ConvertTo-Json -Depth 6) | Set-Content $cfgPath -Encoding UTF8
}
if (Test-Path $clientLog) { Remove-Item $clientLog -Force }

$agent = Start-Process -FilePath $agentExe -ArgumentList '--role=controlled','--no-elevate','--no-discovery','--token','DEMO-2026','--fps','60','--capture','dxgi','--log',$agentLogFile -PassThru -RedirectStandardOutput $agentOut -RedirectStandardError "$outDir\agent-$Tag-$stamp.err.txt"

# 给控制端子进程带上实验开关
if ($MaxRender -gt 0) { $env:LR_MAX_RENDER = "$MaxRender" } else { Remove-Item Env:LR_MAX_RENDER -ErrorAction SilentlyContinue }
if ($Scaler) { $env:LR_SCALER = $Scaler } else { Remove-Item Env:LR_SCALER -ErrorAction SilentlyContinue }
Start-Sleep 3

# 等端口真的起来再拉控制端，否则客户端会回落到"上次连接的设备"，量到的就是另一台机器
$ready = $false
for ($i = 0; $i -lt 30; $i++) {
    try {
        $c = New-Object System.Net.Sockets.TcpClient
        $c.Connect('127.0.0.1', 8765)
        $c.Close()
        $ready = $true
        break
    } catch { Start-Sleep -Milliseconds 400 }
}
if (-not $ready) { Write-Host "被控端未监听 8765，放弃本次测试"; exit 1 }

# 全屏动画铺满被控端那块屏（主屏 3440x1440），控制端窗口随后挪到 4K 副屏
$clip = "$outDir\motion-3440x1440-60.mp4"
if (Test-Path $clip) {
    Start-Process -FilePath $ffplay -ArgumentList '-i',$clip,'-loop','0','-x','3440','-y','1440','-left','0','-top','0','-noborder','-loglevel','error','-an' | Out-Null
} else {
    Start-Process -FilePath $ffplay -ArgumentList '-f','lavfi','-i','testsrc2=s=3440x1440:r=60','-x','3440','-y','1440','-left','0','-top','0','-noborder','-loglevel','error' | Out-Null
}
Start-Sleep 2

$client = Start-Process -FilePath $clientExe -ArgumentList '127.0.0.1','8765','DEMO-2026' -PassThru
Start-Sleep 5
[W.U]::SetWindowPos($client.MainWindowHandle, [IntPtr]::Zero, 3500, 100, 1700, 1000, 0x0048) | Out-Null

# ── 分段采样：t0 = 控制端拉起时刻，按 5s / 30s 两个检查点取 CPU 时间 ──
$t0 = Get-Date
$c0 = $client.TotalProcessorTime.TotalSeconds
$a0 = $agent.TotalProcessorTime.TotalSeconds

function Wait-Until([double]$sec) {
    $remain = $sec - ((Get-Date) - $t0).TotalSeconds
    if ($remain -gt 0) { Start-Sleep $remain }
}

Wait-Until $seg1End
$c5 = $client.TotalProcessorTime.TotalSeconds
$a5 = $agent.TotalProcessorTime.TotalSeconds

Wait-Until $seg2End
$c30 = $client.TotalProcessorTime.TotalSeconds
$a30 = $agent.TotalProcessorTime.TotalSeconds

Wait-Until $Seconds
$cEnd = $client.TotalProcessorTime.TotalSeconds
$aEnd = $agent.TotalProcessorTime.TotalSeconds

function Core-Equivalent([double]$deltaSec, [double]$windowSec) {
    if ($windowSec -le 0.001) { return 0 }
    return $deltaSec / $windowSec
}

$seg1Len = $seg1End
$seg2Len = $seg2End - $seg1End
$seg3Len = [Math]::Max(0.001, $Seconds - $seg2End)

$cpuSeg1C = Core-Equivalent ($c5 - $c0) $seg1Len
$cpuSeg1A = Core-Equivalent ($a5 - $a0) $seg1Len
$cpuSeg2C = Core-Equivalent ($c30 - $c5) $seg2Len
$cpuSeg2A = Core-Equivalent ($a30 - $a5) $seg2Len
$cpuSeg3C = Core-Equivalent ($cEnd - $c30) $seg3Len
$cpuSeg3A = Core-Equivalent ($aEnd - $a30) $seg3Len

# ── 日志按时间戳分段归桶（画面统计 / 心跳）──────────────────────
$stampRe = [regex]'^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3})'
$timeRe  = [regex]'^(\d{2}:\d{2}:\d{2}\.\d{3})'
$inv = [Globalization.CultureInfo]::InvariantCulture

function Get-SegmentName([TimeSpan]$elapsed) {
    if ($elapsed.TotalSeconds -lt $seg1End) { '启动段(0-5s)' }
    elseif ($elapsed.TotalSeconds -lt $seg2End) { '中段(5-30s)' }
    else { '稳态段(30s+)' }
}

function Bucket-Lines([string]$path, [string]$pattern) {
    $buckets = [ordered]@{ '启动段(0-5s)' = @(); '中段(5-30s)' = @(); '稳态段(30s+)' = @() }
    if (-not (Test-Path $path)) { return $buckets }
    foreach ($line in Get-Content $path) {
        if ($line -notmatch $pattern) { continue }
        [datetime]$time = [datetime]::MinValue
        $m = $stampRe.Match($line)
        if ($m.Success) {
            [void][datetime]::TryParseExact($m.Groups[1].Value, 'yyyy-MM-dd HH:mm:ss.fff', $inv, [Globalization.DateTimeStyles]::None, [ref]$time)
        } else {
            $mt = $timeRe.Match($line)
            if ($mt.Success) {
                $today = $t0.Date
                [void][datetime]::TryParseExact($today.ToString('yyyy-MM-dd') + ' ' + $mt.Groups[1].Value, 'yyyy-MM-dd HH:mm:ss.fff', $inv, [Globalization.DateTimeStyles]::None, [ref]$time)
            }
        }
        if ($time -eq [datetime]::MinValue) { continue }
        $buckets[(Get-SegmentName ($time - $t0))] += $line
    }
    return $buckets
}

$clientBuckets = Bucket-Lines $clientLog '画面统计'
$agentBuckets = Bucket-Lines $agentLogFile '心跳'
# 分段埋点（LR_PERF_TRACE=1 才有）：单独一桶，不混进上面两桶，避免打乱既有解析。
$segClientBuckets = Bucket-Lines $clientLog '\[分段\] 端=控制端'
$segAgentBuckets = Bucket-Lines $agentLogFile '\[分段\] 端=被控端'

$lines = @()
$lines += "=== $Tag  场景=$Scenario  TrueColor=$TrueColor  ${Seconds}s ==="
$lines += "场景 A = 回环基准（127.0.0.1）；场景 B = 真机交付（LAN ↔ MENGYAN 23108，本轮不连真机）"
$lines += ""
$lines += "--- 分段 CPU（核等效）---"
$lines += ("启动段 0-5s : client CPU {0:P1} 核 | agent CPU {1:P1} 核" -f $cpuSeg1C, $cpuSeg1A)
$lines += ("中段 5-30s : client CPU {0:P1} 核 | agent CPU {1:P1} 核" -f $cpuSeg2C, $cpuSeg2A)
$lines += ("稳态段 30s+: client CPU {0:P1} 核 | agent CPU {1:P1} 核" -f $cpuSeg3C, $cpuSeg3A)
$lines += ""
foreach ($seg in $clientBuckets.Keys) {
    $lines += "--- 控制端画面统计 · $seg ---"
    if ($clientBuckets[$seg].Count -gt 0) { $lines += $clientBuckets[$seg] | Select-Object -Last 6 } else { $lines += "（无样本）" }
}
$lines += ""
foreach ($seg in $agentBuckets.Keys) {
    $lines += "--- 被控端心跳 · $seg ---"
    if ($agentBuckets[$seg].Count -gt 0) { $lines += $agentBuckets[$seg] | Select-Object -Last 4 } else { $lines += "（无样本）" }
}
$lines += ""
foreach ($seg in $segClientBuckets.Keys) {
    $lines += "--- 控制端分段 · $seg ---"
    if ($segClientBuckets[$seg].Count -gt 0) { $lines += $segClientBuckets[$seg] | Select-Object -Last 3 } else { $lines += "（无样本）" }
}
$lines += ""
foreach ($seg in $segAgentBuckets.Keys) {
    $lines += "--- 被控端分段 · $seg ---"
    if ($segAgentBuckets[$seg].Count -gt 0) { $lines += $segAgentBuckets[$seg] | Select-Object -Last 3 } else { $lines += "（无样本）" }
}
$lines += ""
$lines += Get-ThresholdText
$lines += ""
$lines += "=== 分段表（稳态段最后一条；N/A = 该路径不可测，不是 0）==="
$lines += ("段 | 读数(P50/P95/P99/Max) | 口径")
if ($segClientBuckets['稳态段(30s+)'].Count -gt 0) {
    $last = $segClientBuckets['稳态段(30s+)'][-1]
    $lines += "控制端 | $last"
} else {
    $lines += "控制端 | （无样本，检查 LR_PERF_TRACE=1 是否传给控制端）"
}
if ($segAgentBuckets['稳态段(30s+)'].Count -gt 0) {
    $last = $segAgentBuckets['稳态段(30s+)'][-1]
    $lines += "被控端 | $last"
} else {
    $lines += "被控端 | （无样本：DXGI 路径 S1/S2 进程内不可测，或 --log 未生效）"
}

$lines -join "`r`n" | Tee-Object -FilePath $resFile

Get-Process LanRemote*,ffplay -ErrorAction SilentlyContinue | Stop-Process -Force
