# 编译 LanRemote 虚拟 HID 键鼠驱动（直接用 cl/link，不依赖 VS 驱动工具集）
$ErrorActionPreference = 'Stop'
$wdk = 'C:\Program Files (x86)\Windows Kits\10'
$inc = "$wdk\Include\10.0.26100.0"
$kmLib = "$wdk\Lib\10.0.26100.0\km\x64"
$wdfLib = "$wdk\Lib\wdf\kmdf\x64\1.33"
$src = $PSScriptRoot
$out = Join-Path $src 'out'
New-Item -ItemType Directory -Force -Path $out | Out-Null

$vcvars = 'C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat'

$cmd = @"
call "$vcvars" >nul
cd /d "$out"
cl /nologo /c /kernel /W4 /O2 /utf-8 /D_AMD64_ /DWIN32_LEAN_AND_MEAN ^
   /I"$inc\shared" /I"$inc\km" /I"$wdk\Include\wdf\kmdf\1.33" ^
   /FoLanRemoteVhid.obj "$src\VirtualHid.c"
if errorlevel 1 exit /b 2
link /nologo /DRIVER /SUBSYSTEM:NATIVE /MACHINE:X64 /ENTRY:GsDriverEntry /OUT:LanRemoteVhid.sys ^
   LanRemoteVhid.obj ^
   "$wdfLib\wdfdriverentry.lib" "$wdfLib\wdfldr.lib" ^
   "$kmLib\vhfkm.lib" "$kmLib\BufferOverflowK.lib" ^
   "$kmLib\ntoskrnl.lib" "$kmLib\hal.lib"
if errorlevel 1 exit /b 3
exit /b 0
"@

$bat = Join-Path $out 'build.cmd'
Set-Content -Path $bat -Value $cmd -Encoding ASCII
& cmd /c "$bat"
"exit=$LASTEXITCODE"
Get-ChildItem $out | Select-Object Name,Length | Format-Table -AutoSize