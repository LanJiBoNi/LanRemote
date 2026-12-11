$ErrorActionPreference = 'Continue'
$ff = "D:\ProgramFiles\ffmpeg-n7.0-latest-win64-gpl-7.0\ffmpeg-n7.0-latest-win64-gpl-7.0\bin\ffmpeg.exe"
$in = @('-hide_banner','-nostdin','-f','lavfi','-i','ddagrab=framerate=60:output_idx=0:draw_mouse=0','-an','-t','8')
$enc = @('-c:v','hevc_nvenc','-preset','p1','-tune','ll','-rc','vbr','-cq','20','-b:v','24000k','-maxrate','24000k','-bufsize','6000k','-g','120','-bf','0','-rc-lookahead','0','-zerolatency','1')

function Run($title, $mid) {
    Write-Host "==== $title ===="
    $a = $in + $mid + $enc + @('-f','null','-')
    $out = & $ff @a 2>&1 | Out-String
    $lines = $out -split "`r?`n" | Where-Object { $_ -match 'frame=' -or $_ -match 'rror' }
    if ($lines) { $lines | Select-Object -Last 2 } else { "（无输出）" }
}

Run "A 4:2:0 GPU 直通" @()
Run "B 4:4:4 hwdownload+软转（现方案）" @('-vf','hwdownload,format=bgra,format=yuv444p','-profile:v','rext')
Run "C 4:4:4 scale_cuda（GPU 内转）" @('-vf','scale_cuda=format=yuv444p','-profile:v','rext')