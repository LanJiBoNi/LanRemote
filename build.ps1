# LanRemote 一键构建脚本

<#
# 用法：
#   .\build.ps1                  # 编译 Release 到各自 bin\
#   .\build.ps1 -Configuration Debug
#   .\build.ps1 -Publish         # 额外发布到 dist\，可直接拷贝到别的机器运行
#   .\build.ps1 -Clean           # 先清理再编译
#
# 参数：
#   -Configuration <Debug|Release>  构建配置，默认 Release
#   -Publish        执行 dotnet publish，产出 dist\Agent 与 dist\Client
#   -SelfContained  配合 -Publish，把 .NET 运行时一起打包（目标机无需装 .NET）
#   -Clean          编译前先 dotnet clean
#>

[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$Publish,
    [switch]$SelfContained,
    [switch]$Clean
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
Set-Location $root

function Write-Step([string]$Text) {
    Write-Host ""
    Write-Host "==> $Text" -ForegroundColor Cyan
}

# ── 环境检查 ───────────────────────────────────────────────
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) {
    throw "未找到 dotnet CLI，请先安装 .NET 8 SDK：https://dotnet.microsoft.com/download"
}

$sdkVersion = (& dotnet --version).Trim()
Write-Host "dotnet SDK $sdkVersion" -ForegroundColor DarkGray

$ffmpeg = Get-Command ffmpeg -ErrorAction SilentlyContinue
if ($ffmpeg) {
    Write-Host "ffmpeg    $($ffmpeg.Source)" -ForegroundColor DarkGray
} else {
    Write-Warning "PATH 中没有 ffmpeg。被控端与控制端都需要它才能走 H.264 硬件编解码；否则会退化为原始差分传输。"
}

# ── 清理 ───────────────────────────────────────────────────
if ($Clean) {
    Write-Step "清理"
    & dotnet clean LanRemote.sln -c $Configuration --nologo | Out-Null
    Get-ChildItem -Path $root -Include bin, obj -Recurse -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notlike '*\dist\*' } |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
}

# ── 编译 ───────────────────────────────────────────────────
Write-Step "编译解决方案（$Configuration）"
& dotnet build LanRemote.sln -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) { throw "编译失败" }

$agentExe = Join-Path $root "src\LanRemote.Agent\bin\$Configuration\net8.0-windows\LanRemote.Agent.exe"
$clientExe = Join-Path $root "src\LanRemote.Client\bin\$Configuration\net8.0-windows\LanRemote.exe"

Write-Host ""
Write-Host "被控端：$agentExe" -ForegroundColor Green
Write-Host "控制端：$clientExe" -ForegroundColor Green

# ── 发布 ───────────────────────────────────────────────────
if ($Publish) {
    Write-Step "发布到 dist\"

    $shared = @(
        '--configuration', $Configuration,
        '--nologo',
        '--no-build'
    )
    if ($SelfContained) {
        $shared += @('--self-contained', 'true', '--runtime', 'win-x64')
    } else {
        $shared += @('--self-contained', 'false')
    }

    $targets = @(
        @{ Name = 'Agent';  Project = 'src\LanRemote.Agent\LanRemote.Agent.csproj' },
        @{ Name = 'Client'; Project = 'src\LanRemote.Client\LanRemote.Client.csproj' }
    )

    foreach ($target in $targets) {
        $outDir = Join-Path $root "dist\$($target.Name)"
        & dotnet publish $target.Project @shared -o $outDir
        if ($LASTEXITCODE -ne 0) { throw "发布 $($target.Name) 失败" }
        Write-Host "  → $outDir" -ForegroundColor Green
    }

    # 被控端的包必须放在控制端旁边：控制端一连上被控端，就把"自己旁边这份"和对方的版本比，
    # 版本不一致时可以一键推过去。这里不同步，强制更新就永远没包可推。
    $agentPkg = Join-Path $root "dist\AgentSingle\LanRemote.Agent.exe"
    $clientPkg = Join-Path $root "dist\ClientSingle\LanRemote.Agent.exe"
    if ((Test-Path -LiteralPath $agentPkg) -and (Test-Path -LiteralPath (Split-Path $clientPkg))) {
        Copy-Item -LiteralPath $agentPkg -Destination $clientPkg -Force
        Write-Host "  已把最新被控端包放到控制端目录（版本不一致时一键推送）" -ForegroundColor Green
    }

    # 反过来也一样：控制端包里也放一份，被控端手里有它才能把"更新控制端"这条路走通
    $clientSingle = Join-Path $root "dist\ClientSingle\LanRemote.Client.exe"
    $agentSideClient = Join-Path $root "dist\AgentSingle\LanRemote.Client.exe"
    if ((Test-Path -LiteralPath $clientSingle) -and (Test-Path -LiteralPath (Split-Path $agentSideClient))) {
        Copy-Item -LiteralPath $clientSingle -Destination $agentSideClient -Force
        Write-Host "  已把最新控制端包放到被控端目录（控制端较旧时可由被控端反向提供）" -ForegroundColor Green
    }

    # ffmpeg 不在 PATH 时给个提示
    if (-not $ffmpeg) {
        Write-Host ""
        Write-Warning "发布目录里没有 ffmpeg.exe。请把它放到 dist\Agent\ 与 dist\Client\ 下，或设置环境变量 LANREMOTE_FFMPEG 指向它。"
    }

    Write-Host ""
    Write-Host "完成。把 dist\Agent 拷到被控机、dist\Client 拷到操作机即可。" -ForegroundColor Green
}

Write-Step "结束"
