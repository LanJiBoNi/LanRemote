param(
    [string[]]$FpsList = @(30, 45, 60, 90, 120, 144),
    [int]$WarmupSec = 12,
    [int]$SteadySec = 12,
    [string]$HostIp = "192.168.31.8",
    [int]$Port = 8765,
    [string]$Token = "LAN2026"
)
# 帧率矩阵真机回归（v2）：只在本机(LAN)起控制端连 MENGYAN 被控端；绝不在本机起被控端。
# v2 口径：每场景清主日志+diag、独立归档；summary 行补 关键帧/重复pts/丢帧/迟到/POC/DTS/重建计数。
$ErrorActionPreference = 'Continue'
$root = "D:\Program Files\DouBao\yuankong\LanRemote"
$pkg = "$root\_pkg\test-20261213\Client"
$clientExe = "$pkg\LanRemote.exe"
$outDir = "$root\docs\perf"
$stamp = Get-Date -Format "HHmmss"
$summary = "$outDir\matrix-fps-$stamp.txt"

function Get-LatestDiagLog([string]$diagDir) {
    if (-not (Test-Path $diagDir)) { return $null }
    $f = Get-ChildItem $diagDir -File -Filter "*-session.log" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    return $f?.FullName
}

function Wait-LatestDiagLog([string]$diagDir, [int]$timeoutSec = 3) {
    $deadline = (Get-Date).AddSeconds($timeoutSec)
    do {
        $log = Get-LatestDiagLog $diagDir
        if ($log) { return $log }
        Start-Sleep -Milliseconds 300
    } while ((Get-Date) -lt $deadline)
    return $null
}

function Copy-Archived([string]$src, [string]$dst) {
    if (-not $src -or -not (Test-Path $src)) { return }
    try { Copy-Item $src $dst -Force }
    catch { Start-Sleep -Milliseconds 400; Copy-Item $src $dst -Force -ErrorAction SilentlyContinue }
}

function Count-Metric([object[]]$lines, [string]$pattern) {
    $total = 0; $lastMatch = $false
    foreach ($l in $lines) {
        if ($l -match $pattern) { $total++; $lastMatch = $true }
        elseif ($l -match "Last message repeated (\d+) times") {
            if ($lastMatch) { $total += [int]$Matches[1] }
            $lastMatch = $false
        }
        else { $lastMatch = $false }
    }
    return $total
}

function Stop-TestProcesses {
    Get-Process LanRemote -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Get-Process ffmpeg -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep 2
}

$rows = @()
foreach ($fps in $FpsList) {
    Stop-TestProcesses

    $log = "$pkg\LanRemote.log"
    $diagDir = "$pkg\diag"
    if (Test-Path $log) { Remove-Item $log -Force -ErrorAction SilentlyContinue }
    if (Test-Path $diagDir) { Get-ChildItem $diagDir -File | Remove-Item -Force -ErrorAction SilentlyContinue }

    $p = Start-Process -FilePath $clientExe -ArgumentList @($HostIp, "$Port", $Token, "$fps", "--mode=native") -WorkingDirectory $pkg -PassThru
    Start-Sleep -Seconds ($WarmupSec + $SteadySec)

    # 先停客户端与孤儿 ffmpeg，让 diag 冲刷，再读日志。
    Stop-TestProcesses

    $main = if (Test-Path $log) { Get-Content $log } else { @() }
    $diagLog = Wait-LatestDiagLog $diagDir
    $diag = if ($diagLog -and (Test-Path $diagLog)) { Get-Content $diagLog } else { @() }

    $stats = $main | Where-Object { $_ -match "画面统计" }
    $show = $diag | Where-Object { $_ -match "\[显示\]" }
    $lastStats = if ($stats.Count -gt 0) { $stats[-1] } else { "（无画面统计）" }
    $lastShow = if ($show.Count -gt 0) { $show[-1] } else { "（无 [显示] 样本）" }

    $rebuildCount = Count-Metric ($main + $diag) "解码重建"
    $kfSrc = if ($lastShow -match "关键帧=请求") { $lastShow } else { $lastStats }
    $dupSrc = if ($lastShow -match "重复pts") { $lastShow } else { $lastStats }
    $kfReq = "-"; $kfRcv = "-"; $dupPts = "-"
    if ($kfSrc -match "关键帧=请求(\d+)/收到(\d+)") { $kfReq = $Matches[1]; $kfRcv = $Matches[2] }
    if ($dupSrc -match "重复pts=(\d+)") { $dupPts = $Matches[1] }
    $pocCount = Count-Metric ($main + $diag) "Could not find ref"
    $dtsCount = Count-Metric ($main + $diag) "non monotonically increasing dts"

    $archMain = "$outDir\matrix-fps-$fps-$stamp.log"
    $archDiag = "$outDir\matrix-fps-$fps-$stamp-diag.log"
    Copy-Archived $log $archMain
    Copy-Archived $diagLog $archDiag

    $rows += "=== fps=$fps pid=$($p.Id) exited=$($p.HasExited) ==="
    $rows += "重建次数=$rebuildCount 关键帧=请求$kfReq/收到$kfRcv 重复pts=$dupPts POC告警=$pocCount DTS告警=$dtsCount"
    $rows += $lastStats
    if ($show.Count -gt 0) { $rows += $lastShow }
    $rows += "归档：$(Split-Path $archMain -Leaf)" + $(if ($diagLog) { " / $(Split-Path $archDiag -Leaf)" } else { "" })
    $rows += ""

    Start-Sleep 2
}
$rows | Tee-Object -FilePath $summary
"结果已写入：$summary"
