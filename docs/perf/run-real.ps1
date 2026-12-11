param(
    [int]$Seconds = 40,
    [string]$Tag = "real",
    [string]$HostIp = "192.168.31.8",
    [int]$Port = 8765,
    [string]$Token = "LAN2026"
)
# 真机验收采集：只在本机(LAN)起「控制端」连 MENGYAN 的「被控端」。
# 绝不在本机起 --role=controlled，被控端只允许是 MENGYAN。
$ErrorActionPreference = 'Continue'
$root = "D:\Program Files\DouBao\yuankong\LanRemote"
$clientExe = "$root\src\LanRemote.Client\bin\Release\net8.0-windows\LanRemote.exe"
$clientLog = "$root\src\LanRemote.Client\bin\Release\net8.0-windows\LanRemote.log"
$outDir = "$root\docs\perf"
$stamp = Get-Date -Format "HHmmss"
$resFile = "$outDir\real-$Tag-$stamp.txt"

# 只清本机控制端残留，绝不碰被控端进程/服务
Get-Process LanRemote -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep 1
if (Test-Path $clientLog) { Remove-Item $clientLog -Force }

$env:LR_PERF_TRACE = "1"
$client = Start-Process -FilePath $clientExe -ArgumentList $HostIp, "$Port", $Token -PassThru
$t0 = Get-Date

# 挪到 4K 副屏，不遮挡主屏
Start-Sleep 4
try {
    Add-Type -Namespace W2 -Name U2 -MemberDefinition '[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int cx, int cy, uint f);'
    [W2.U2]::SetWindowPos($client.MainWindowHandle, [IntPtr]::Zero, 3500, 100, 1700, 1000, 0x0048) | Out-Null
} catch {}

$c0 = $client.TotalProcessorTime.TotalSeconds
Start-Sleep -Seconds $Seconds
$cEnd = $client.TotalProcessorTime.TotalSeconds
$core = if ($Seconds -gt 0) { ($cEnd - $c0) / $Seconds } else { 0 }

$stampRe = [regex]'^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3})'
$inv = [Globalization.CultureInfo]::InvariantCulture
function Buckets([string]$path, [string]$pattern) {
    $b = [ordered]@{ '启动段(0-5s)'=@(); '中段(5-30s)'=@(); '稳态段(30s+)'=@() }
    if (-not (Test-Path $path)) { return $b }
    foreach ($line in Get-Content $path) {
        if ($line -notmatch $pattern) { continue }
        $m = $stampRe.Match($line)
        if (-not $m.Success) { continue }
        [datetime]$t = [datetime]::MinValue
        [void][datetime]::TryParseExact($m.Groups[1].Value, 'yyyy-MM-dd HH:mm:ss.fff', $inv, [Globalization.DateTimeStyles]::None, [ref]$t)
        $el = ($t - $t0).TotalSeconds
        $k = if ($el -lt 5) { '启动段(0-5s)' } elseif ($el -lt 30) { '中段(5-30s)' } else { '稳态段(30s+)' }
        $b[$k] += $line
    }
    return $b
}

$statB   = Buckets $clientLog '画面统计'
$segB    = Buckets $clientLog '\[分段\] 端=控制端'

$lines = @()
$lines += "=== $Tag  真机 LAN(控制端) -> MENGYAN(被控端) ${HostIp}:${Port}  ${Seconds}s ==="
$lines += ("控制端 CPU 稳态 {0:P1} 核" -f $core)
foreach ($k in $statB.Keys) {
    $lines += "--- 控制端画面统计 · $k ---"
    if ($statB[$k].Count -gt 0) { $lines += ($statB[$k] | Select-Object -Last 3) } else { $lines += "（无样本）" }
}
$lines += ""
$lines += "--- 控制端分段 · 稳态段最后一条 ---"
if ($segB['稳态段(30s+)'].Count -gt 0) { $lines += $segB['稳态段(30s+)'][-1] } else { $lines += "（无样本）" }
$lines -join "`r`n" | Tee-Object -FilePath $resFile

# 收尾：只关本机控制端，被控端保持运行
Get-Process LanRemote -ErrorAction SilentlyContinue | Stop-Process -Force
"控制端已退出；被控端(MENGYAN)未受影响"
