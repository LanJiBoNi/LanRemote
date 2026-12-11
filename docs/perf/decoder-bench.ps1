$ErrorActionPreference = 'Continue'
$ff = "D:\ProgramFiles\ffmpeg-n7.0-latest-win64-gpl-7.0\ffmpeg-n7.0-latest-win64-gpl-7.0\bin\ffmpeg.exe"
$dir = "D:\Program Files\DouBao\yuankong\LanRemote\docs\perf"

function Probe($title, $argsList) {
    Write-Host "==== $title ===="
    $sw = [Diagnostics.Stopwatch]::StartNew()
    # 输出丢进 NUL，不进 PowerShell 管道，避免 20MB/帧把内存撑爆
    $o = & $ff @argsList 2>&1 | Out-String
    $sw.Stop()
    $line = ($o -split "`r?`n" | Where-Object { $_ -match 'frame=' -or $_ -match 'rror' } | Select-Object -Last 1)
    $sec = [math]::Max(0.01, $sw.Elapsed.TotalSeconds)
    Write-Host ("{0}`n    墙钟 {1:N2}s → 3440x1440@60 等效 {2:N1} fps" -f $line, $sw.Elapsed.TotalSeconds, (360.0 / $sec))
}

$dec = @('-hide_banner','-nostdin','-hwaccel','cuda','-probesize','65536','-analyzeduration','0','-flags','low_delay','-threads','4','-thread_type','slice')

Probe "解码 4:4:4 · cuda · 原生" ($dec + @('-f','hevc','-i',"$dir\t444.hevc",'-fps_mode','passthrough','-f','rawvideo','-pix_fmt','bgra','-y','NUL'))
Probe "解码 4:4:4 · cuda · 缩 2560x1072（现方案）" ($dec + @('-f','hevc','-i',"$dir\t444.hevc",'-vf','scale=2560:1072:flags=fast_bilinear','-fps_mode','passthrough','-f','rawvideo','-pix_fmt','bgra','-y','NUL'))
Probe "解码 4:4:4 · 纯软解 · 原生" (@('-hide_banner','-nostdin','-probesize','65536','-analyzeduration','0','-flags','low_delay','-f','hevc','-i',"$dir\t444.hevc",'-fps_mode','passthrough','-f','rawvideo','-pix_fmt','bgra','-y','NUL'))
Probe "解码 4:2:0 · cuda · 原生" ($dec + @('-f','hevc','-i',"$dir\t420.hevc",'-fps_mode','passthrough','-f','rawvideo','-pix_fmt','bgra','-y','NUL'))