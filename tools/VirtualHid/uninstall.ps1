# 卸载 LanRemote 虚拟 HID 键鼠驱动，并把测试签名关掉（必须管理员）
$ErrorActionPreference = 'Continue'
$devgen = 'C:\Program Files (x86)\Windows Kits\10\Tools\10.0.26100.0\x64\devgen.exe'
$pkg = Join-Path $PSScriptRoot 'pkg'

if (-not (New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host "请以管理员身份运行" -ForegroundColor Red; exit 1
}

Write-Host "[1/4] 移除根枚举设备"
& $devgen /remove /bus ROOT /instance 1 2>&1 | Out-Null

Write-Host "[2/4] 删除驱动包"
pnputil /delete-driver LanRemoteVhid.inf /uninstall /force 2>&1 | Out-Null

Write-Host "[3/4] 关闭测试签名"
bcdedit /set testsigning off | Out-Null

Write-Host "[4/4] 从证书库移除测试证书"
Get-ChildItem Cert:\LocalMachine\Root, Cert:\LocalMachine\TrustedPublisher |
    Where-Object { $_.Subject -eq 'CN=LanRemote Test Signing' } | Remove-Item -Force -ErrorAction SilentlyContinue

Write-Host "卸载完成，重启后测试签名状态彻底恢复。" -ForegroundColor Green