param(
    [bool]$TrueColor = $false,
    [int]$Seconds = 30,
    [string]$Tag = "run",
    [int]$MaxRender = 0,
    [string]$Scaler = ""
)

$ErrorActionPreference = 'Continue'
$root = "D:\Program Files\DouBao\yuankong\LanRemote"
$ffplay = "D:\ProgramFiles\ffmpeg-n7.0-latest-win64-gpl-7.0\ffmpeg-n7.0-latest-win64-gpl-7.0\bin\ffplay.exe"
$agentExe = "$root\src\LanRemote.Client\bin\Release\net8.0-windows\LanRemote.exe"  # 单 exe：同一个程序按 --role 起被控
$clientExe = "$root\src\LanRemote.Client\bin\Release\net8.0-windows\LanRemote.exe"
$clientLog = "$root\src\LanRemote.Client\bin\Release\net8.0-windows\LanRemote.log"
$outDir = "$root\docs\perf"
$stamp = Get-Date -Format "HHmmss"
$agentOut = "$outDir\agent-$Tag-$stamp.txt"
$resFile = "$outDir\result-$Tag-$stamp.txt"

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

$agent = Start-Process -FilePath $agentExe -ArgumentList '--role=controlled','--no-elevate','--no-discovery','--token','DEMO-2026','--fps','60','--capture','dxgi' -PassThru -RedirectStandardOutput $agentOut -RedirectStandardError "$outDir\agent-$Tag-$stamp.err.txt"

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

Start-Sleep 6
$c0 = $client.TotalProcessorTime.TotalSeconds
$a0 = $agent.TotalProcessorTime.TotalSeconds
Start-Sleep $Seconds
$c1 = $client.TotalProcessorTime.TotalSeconds
$a1 = $agent.TotalProcessorTime.TotalSeconds

$lines = @()
$lines += "=== $Tag  TrueColor=$TrueColor  ${Seconds}s ==="
$lines += ("client CPU {0:P0} 核 | agent CPU {1:P0} 核" -f (($c1 - $c0) / $Seconds), (($a1 - $a0) / $Seconds))
$lines += "--- 被控端出帧（每 3 秒） ---"
$lines += (Get-Content $agentOut -Tail 40 | Select-String -Pattern '心跳|编码器已启动|画质已调整|回退' | Select-Object -Last 12 | ForEach-Object { $_.Line })
$lines += "--- 控制端画面统计（每 5 秒） ---"
$lines += (Get-Content $clientLog -Tail 30 | Select-String -Pattern '画面统计|画面 ' | Select-Object -Last 8 | ForEach-Object { $_.Line })
$lines -join "`r`n" | Tee-Object -FilePath $resFile

Get-Process LanRemote*,ffplay -ErrorAction SilentlyContinue | Stop-Process -Force

