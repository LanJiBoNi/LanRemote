call "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat" >nul
cd /d "D:\Program Files\DouBao\yuankong\LanRemote\tools\VirtualHid\out"
cl /nologo /c /kernel /W4 /O2 /utf-8 /D_AMD64_ /DWIN32_LEAN_AND_MEAN ^
   /I"C:\Program Files (x86)\Windows Kits\10\Include\10.0.26100.0\shared" /I"C:\Program Files (x86)\Windows Kits\10\Include\10.0.26100.0\km" /I"C:\Program Files (x86)\Windows Kits\10\Include\wdf\kmdf\1.33" ^
   /FoLanRemoteVhid.obj "D:\Program Files\DouBao\yuankong\LanRemote\tools\VirtualHid\VirtualHid.c"
if errorlevel 1 exit /b 2
link /nologo /DRIVER /SUBSYSTEM:NATIVE /MACHINE:X64 /ENTRY:GsDriverEntry /OUT:LanRemoteVhid.sys ^
   LanRemoteVhid.obj ^
   "C:\Program Files (x86)\Windows Kits\10\Lib\wdf\kmdf\x64\1.33\wdfdriverentry.lib" "C:\Program Files (x86)\Windows Kits\10\Lib\wdf\kmdf\x64\1.33\wdfldr.lib" ^
   "C:\Program Files (x86)\Windows Kits\10\Lib\10.0.26100.0\km\x64\vhfkm.lib" "C:\Program Files (x86)\Windows Kits\10\Lib\10.0.26100.0\km\x64\BufferOverflowK.lib" ^
   "C:\Program Files (x86)\Windows Kits\10\Lib\10.0.26100.0\km\x64\ntoskrnl.lib" "C:\Program Files (x86)\Windows Kits\10\Lib\10.0.26100.0\km\x64\hal.lib"
if errorlevel 1 exit /b 3
exit /b 0
