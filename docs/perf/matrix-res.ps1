param(
    [string[]]$FpsList = @("60"),
    [int]$WarmupSec = 8,
    [int]$ReceiptTimeoutSec = 20,
    [int]$SteadySec = 12,
    [string]$HostIp = "192.168.31.8",
    [int]$Port = 8765,
    [string]$Token = "LAN2026"
)
# 分辨率 / 虚拟屏 × 帧率矩阵真机回归（v3）：只在本机(LAN)起控制端连 MENGYAN 被控端；绝不在本机起被控端。
# -FpsList @(30,60) 可跑分辨率×帧率组合矩阵；归档/计数口径沿用 v2。
# v2 口径（针对首矩阵"采样早于回执、日志被覆盖未留存"两个问题）：
#   1. 每场景先等「改分辨率回执 / 改分辨率未生效」出现（或 ReceiptTimeoutSec 超时），再进入稳态窗口；
#   2. 每场景主日志 + 最新一份会话 diag 日志单独归档到 docs/perf/matrix-res-<场景>-HHmmss.log；
#   3. 统计行全量记录：收包/解码/显示/在途/丢帧/迟到/重复pts/关键帧(请求/收到)/回执时刻/解码重建次数。
#
# 覆盖三模式：
#   native  跟随被控端（物理原生，直采）
#   client  跟随当前显示屏（按控制端本机屏尺寸建超级屏）
#   custom  其他分辨率（按 --res 建超级屏，物理屏保持无信号；断开自动还原）

$ErrorActionPreference = 'Continue'
# -File 命令行不会把 "30,60" 拆成 int[]，这里手动拆逗号去空白后转 int。
$fpsList = $FpsList | ForEach-Object { $_ -split ',' } | ForEach-Object { [int]::Parse($_.Trim()) }
$root = "D:\Program Files\DouBao\yuankong\LanRemote"
$pkg = "$root\_pkg\test-20261213\Client"
$clientExe = "$pkg\LanRemote.exe"
$outDir = "$root\docs\perf"
$stamp = Get-Date -Format "HHmmss"
$summary = "$outDir\matrix-res-$stamp.txt"

$scenarios = @(
    @{ Name = "native-follow-agent";     Mode = "native";  Res = "" },
    @{ Name = "client-follow-local";     Mode = "client";  Res = "" },
    @{ Name = "custom-1920x1080";        Mode = "custom";  Res = "1920x1080" },
    @{ Name = "custom-2560x1600";        Mode = "custom";  Res = "2560x1600" },
    @{ Name = "custom-2560x1440";        Mode = "custom";  Res = "2560x1440" },
    @{ Name = "custom-3440x1440";        Mode = "custom";  Res = "3440x1440" },
    @{ Name = "custom-3840x2160";        Mode = "custom";  Res = "3840x2160" }
)

function Get-LatestDiagLog([string]$diagDir) {
    if (-not (Test-Path $diagDir)) { return $null }
    $f = Get-ChildItem $diagDir -File -Filter "*-session.log" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    return $f?.FullName
}

# 进程停止后 diag 会话文件可能还在冲刷/落盘：轮询最多 3s 等文件出现，避免归档取空。
function Wait-LatestDiagLog([string]$diagDir, [int]$timeoutSec = 3) {
    $deadline = (Get-Date).AddSeconds($timeoutSec)
    do {
        $log = Get-LatestDiagLog $diagDir
        if ($log) { return $log }
        Start-Sleep -Milliseconds 300
    } while ((Get-Date) -lt $deadline)
    return $null
}

# 复制归档，遇文件占用重试一次。
function Copy-Archived([string]$src, [string]$dst) {
    if (-not $src -or -not (Test-Path $src)) { return }
    try { Copy-Item $src $dst -Force }
    catch { Start-Sleep -Milliseconds 400; Copy-Item $src $dst -Force -ErrorAction SilentlyContinue }
}

# ffmpeg stderr 会把重复告警折叠成 "Last message repeated N times"；紧跟在匹配告警行之后时，把 N 并入计数。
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
foreach ($sc in $scenarios) {
  foreach ($fps in $fpsList) {
    Write-Host "[run] $($sc.Name) fps=$fps 清理旧进程"
    Stop-TestProcesses

    $log = "$pkg\LanRemote.log"
    $diagDir = "$pkg\diag"
    if (Test-Path $log) { Remove-Item $log -Force -ErrorAction SilentlyContinue }
    if (Test-Path $diagDir) { Get-ChildItem $diagDir -File | Remove-Item -Force -ErrorAction SilentlyContinue }

    $argList = @($HostIp, "$Port", $Token, "$fps", "--mode=$($sc.Mode)")
    if (-not [string]::IsNullOrWhiteSpace($sc.Res)) { $argList += "--res=$($sc.Res)" }

    Write-Host "[run] $($sc.Name) fps=$fps 启动客户端"
    $p = Start-Process -FilePath $clientExe -ArgumentList $argList -WorkingDirectory $pkg -PassThru

    # ① 等回执：成功「改分辨率回执：」或失败「改分辨率未生效：」；native 还原物理屏也会回 DisplayMode 回执。
    $receiptSeen = $false
    $receiptLine = "（未收到回执）"
    $receiptTime = "（无）"
    $waitDeadline = (Get-Date).AddSeconds($ReceiptTimeoutSec)
    Start-Sleep -Seconds $WarmupSec
    while ((-not $receiptSeen) -and (Get-Date) -lt $waitDeadline) {
        if (Test-Path $log) {
            $hit = Get-Content $log | Where-Object { $_ -match "改分辨率回执：|改分辨率未生效：" } | Select-Object -Last 1
            if ($hit) {
                $receiptSeen = $true
                $receiptLine = $hit
                if ($hit -match '^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3})') { $receiptTime = $Matches[1] }
            }
        }
        if (-not $receiptSeen) { Start-Sleep -Milliseconds 500 }
    }

    # ② 回执到位（或超时）后再进稳态窗口，避免把建屏/重建抖动算进稳态帧率。
    Start-Sleep -Seconds $SteadySec

    # 先停进程（含孤儿 ffmpeg），让 diag 会话日志冲刷落盘；再读主日志与 diag。
    Write-Host "[run] $($sc.Name) fps=$fps 停止被测进程"
    Stop-TestProcesses

    Write-Host "[run] $($sc.Name) fps=$fps 读取日志"
    $diagLog = Wait-LatestDiagLog $diagDir
    $main = if (Test-Path $log) { Get-Content $log } else { @() }
    # 回执若在轮询窗口内被日志缓冲盖住，回退到最终主日志里捞最后一条。
    if (-not $receiptSeen) {
        $hit = $main | Where-Object { $_ -match "改分辨率回执：|改分辨率未生效：" } | Select-Object -Last 1
        if ($hit) {
            $receiptSeen = $true; $receiptLine = $hit
            if ($hit -match '^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3})') { $receiptTime = $Matches[1] }
        }
    }
    $diag = if ($diagLog -and (Test-Path $diagLog)) { Get-Content $diagLog } else { @() }

    $stats = $main | Where-Object { $_ -match "画面统计" }
    # [显示] 样本只写 diag 会话日志（主日志没有）；diag 缺失时回退主统计行。
    $show = $diag | Where-Object { $_ -match "\[显示\]" }
    $lastStats = if ($stats.Count -gt 0) { $stats[-1] } else { "（无画面统计）" }
    $lastShow = if ($show.Count -gt 0) { $show[-1] } else { "（无 [显示] 样本）" }

    # ③ 全量计数：解码重建次数（主日志 + diag）、关键帧请求/收到、重复pts、丢帧/迟到。
    $rebuildCount = (@($main + $diag | Where-Object { $_ -match "解码重建" })).Count
    # 关键帧/重复pts 优先取 [显示] 样本，缺失时回退到末条画面统计行（两条口径字段一致）。
    $kfSrc = if ($lastShow -match "关键帧=请求") { $lastShow } else { $lastStats }
    $dupSrc = if ($lastShow -match "重复pts") { $lastShow } else { $lastStats }
    $kfReq = "-"; $kfRcv = "-"; $dupPts = "-"
    if ($kfSrc -match "关键帧=请求(\d+)/收到(\d+)") { $kfReq = $Matches[1]; $kfRcv = $Matches[2] }
    if ($dupSrc -match "重复pts=(\d+)") { $dupPts = $Matches[1] }

    $pocCount = Count-Metric ($main + $diag) "Could not find ref"
    $dtsCount = Count-Metric ($main + $diag) "non monotonically increasing dts"

    $archMain = "$outDir\matrix-res-$($sc.Name)-fps$fps-$stamp.log"
    $archDiag = "$outDir\matrix-res-$($sc.Name)-fps$fps-$stamp-diag.log"
    Copy-Archived $log $archMain
    Copy-Archived $diagLog $archDiag

    $rows += "=== $($sc.Name) mode=$($sc.Mode) res=$($sc.Res) fps=$fps pid=$($p.Id) exited=$($p.HasExited) ==="
    $rows += "回执时刻=$receiptTime 重建次数=$rebuildCount 关键帧=请求$kfReq/收到$kfRcv 重复pts=$dupPts POC告警=$pocCount DTS告警=$dtsCount"
    $rows += $receiptLine
    $rows += $lastStats
    $rows += $lastShow
    $rows += "归档：$(Split-Path $archMain -Leaf)" + $(if ($diagLog) { " / $(Split-Path $archDiag -Leaf)" } else { "" })
    $rows += ""
    Write-Host "[run] $($sc.Name) fps=$fps 完成 POC=$pocCount DTS=$dtsCount"

    Start-Sleep 2
  }
}

$rows | Tee-Object -FilePath $summary
"结果已写入：$summary"
