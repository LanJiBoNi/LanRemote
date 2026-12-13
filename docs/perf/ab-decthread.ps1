param(
    [string]$HostIp = "192.168.31.8",
    [int]$Port = 8765,
    [string]$Token = "LAN2026",
    [int]$WarmupSec = 8,
    [int]$SteadySec = 12
)
# 解码线程模型 A/B：native 物理屏 2560×1600@60，分别用 slice / single / frame 跑同一档，
# 对比 POC 缺引用、解码 fps、显示 fps、迟到/挤队。只起控制端连 MENGYAN，绝不在本机起被控端。
$ErrorActionPreference = 'Continue'
$root = "D:\Program Files\DouBao\yuankong\LanRemote"
$pkg = "$root\_pkg\test-20261213\Client"
$clientExe = "$pkg\LanRemote.exe"
$outDir = "$root\docs\perf"
$stamp = Get-Date -Format "HHmmss"

$modes = @("slice", "single", "frame")
$rows = @()

function Stop-TestProcesses {
    Get-Process LanRemote -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Get-Process ffmpeg -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep 2
}

foreach ($dm in $modes) {
    Stop-TestProcesses
    $log = "$pkg\LanRemote.log"
    $diagDir = "$pkg\diag"
    if (Test-Path $log) { Remove-Item $log -Force -ErrorAction SilentlyContinue }
    if (Test-Path $diagDir) { Get-ChildItem $diagDir -File | Remove-Item -Force -ErrorAction SilentlyContinue }

    Write-Host "[ab] LR_DECTHREAD=$dm 启动客户端"
    $env:LR_DECTHREAD = $dm
    $p = Start-Process -FilePath $clientExe -ArgumentList @($HostIp, "$Port", $Token, "60", "--mode=native") -WorkingDirectory $pkg -PassThru

    Start-Sleep -Seconds $WarmupSec
    Start-Sleep -Seconds $SteadySec
    Stop-TestProcesses

    $main = if (Test-Path $log) { Get-Content $log } else { @() }
    $diagFile = Get-ChildItem $diagDir -File -Filter "*-session.log" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    $diag = if ($diagFile) { Get-Content $diagFile.FullName } else { @() }

    $poc = (@($main + $diag | Where-Object { $_ -match "Could not find ref" })).Count
    $dts = (@($main + $diag | Where-Object { $_ -match "non monotonically increasing dts" })).Count
    $lastStats = ($main | Where-Object { $_ -match "画面统计" } | Select-Object -Last 1)
    $rebuild = (@($main + $diag | Where-Object { $_ -match "解码重建" })).Count

    $archMain = "$outDir\ab-decthread-$dm-$stamp.log"
    Copy-Item $log $archMain -Force -ErrorAction SilentlyContinue

    $rows += "=== LR_DECTHREAD=$dm pid=$($p.Id) exited=$($p.HasExited) ==="
    $rows += "POC=$poc DTS=$dts 重建=$rebuild"
    $rows += $lastStats
    $rows += "归档：$(Split-Path $archMain -Leaf)"
    $rows += ""
    Write-Host "[ab] $dm 完成 POC=$poc DTS=$dts"
}

$env:LR_DECTHREAD = $null
$rows | Tee-Object -FilePath "$outDir\ab-decthread-$stamp.txt"
"结果已写入：$outDir\ab-decthread-$stamp.txt"
