param(
    [string]$Root = "D:\Program Files\DouBao\yuankong\LanRemote",
    [int]$IntervalSec = 5
)
# 真机测试期间的只读后台监控：不连远端、不起被控端、不发控制指令，只读本机控制端日志。
# 每 IntervalSec 秒抓一条最新画面统计 + 新增异常行，追加到 live-monitor 档案。
$pkg = Join-Path $Root "_pkg\test-20261213\Client"
$log = Join-Path $pkg "LanRemote.log"
$diagDir = Join-Path $pkg "diag"
$out = Join-Path $Root "docs\perf\live-monitor-$(Get-Date -Format 'HHmmss').log"

"=== 实时监控启动 $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')  日志=$log ===" | Out-File $out -Encoding utf8
$seenLines = @{}

function Get-LatestDiag {
    if (Test-Path $diagDir) {
        Get-ChildItem $diagDir -File -Filter "*-session.log" -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
    } else { $null }
}

while ($true) {
    $ts = Get-Date -Format "HH:mm:ss"
    $lines = @()
    if (Test-Path $log) { $lines += Get-Content $log -ErrorAction SilentlyContinue }
    $diag = Get-LatestDiag
    if ($diag) { $lines += Get-Content $diag.FullName -ErrorAction SilentlyContinue }

    $lastStats = ($lines | Where-Object { $_ -match "画面统计" } | Select-Object -Last 1)
    $anomalies = @()
    foreach ($ln in $lines) {
        if ($seenLines.ContainsKey($ln)) { continue }
        $seenLines[$ln] = $true
        if ($ln -match "Could not find ref|non monotonically increasing dts|解码重建|出首帧|missing picture|解码器已启动|错误|Exception|黑屏|0 fps|迟到|挤队|丢帧|请求关键帧") {
            $anomalies += $ln
        }
    }

    $snap = "[$ts]"
    if ($lastStats) { $snap += " " + $lastStats.Trim() } else { $snap += " (暂无画面统计)" }
    $snap | Out-File $out -Append -Encoding utf8
    foreach ($a in $anomalies) { "  ! $a" | Out-File $out -Append -Encoding utf8 }

    Start-Sleep -Seconds $IntervalSec
}
