# 安装 LanRemote 虚拟 HID 键鼠驱动
#
# 前提（缺一不可）：
#   1) 管理员权限
#   2) BIOS/UEFI 里关闭 Secure Boot（安全启动开着时，测试签名驱动一律加载不了，
#      bcdedit 也改不动 testsigning）
#   3) 允许重启一次（testsigning 要重启才生效）
#
# 用法：
#   .\install.ps1              正常安装
#   .\install.ps1 -CheckOnly   只看环境检查结果
#
# 本脚本不依赖 WDK：没有 devgen 时用 SetupAPI 自己创建 Root 设备节点。

param(
    [switch]$CheckOnly
)

$ErrorActionPreference = 'Stop'
$pkg = Join-Path $PSScriptRoot 'pkg'
$inf = Join-Path $pkg 'LanRemoteVhid.inf'
$cer = Join-Path $pkg 'LanRemoteTest.cer'
$hwid = 'Root\LanRemoteVhid'
$instanceName = 'LanRemoteVhid'
$serviceName = 'LanRemoteVhid'

function Test-Admin {
    (New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-SecureBootState {
    $v = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\SecureBoot\State' -ErrorAction SilentlyContinue).UEFISecureBootEnabled
    if ($null -eq $v) { return -1 } else { return [int]$v }
}

function Get-TestSigningState {
    $opts = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control' -Name SystemStartOptions -ErrorAction SilentlyContinue).SystemStartOptions
    if ($opts -match 'TESTSIGNING') { return $true } else { return $false }
}

$setupApiSource = @'
using System;
using System.Runtime.InteropServices;

public static class RootDev
{
    [StructLayout(LayoutKind.Sequential)]
    public struct SP_DEVINFO_DATA
    {
        public int cbSize;
        public Guid ClassGuid;
        public int DevInst;
        public IntPtr Reserved;
    }

    const int DICD_GENERATE_ID = 0x00000001;
    const int SPDRP_HARDWAREID = 0x00000001;
    const int DIF_REGISTERDEVICE = 0x00000019;
    const int INSTALLFLAG_FORCE = 0x00000001;

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid ClassGuid, IntPtr hwndParent);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiCreateDeviceInfo(IntPtr DeviceInfoSet, string DeviceName, ref Guid ClassGuid,
        string DeviceDescription, IntPtr hwndParent, int CreationFlags, ref SP_DEVINFO_DATA DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiSetDeviceRegistryProperty(IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData,
        int Property, byte[] PropertyBuffer, int PropertyBufferSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiCallClassInstaller(int InstallFunction, IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool UpdateDriverForPlugAndPlayDevices(IntPtr hwndParent, string HardwareId,
        string FullInfPath, int InstallFlags, out bool bRebootRequired);

    public static string CreateNode(string instanceName, string hardwareId)
    {
        Guid classGuid = new Guid("745a17a0-74d3-11d0-b6fe-00a0c90f57da"); // HIDClass
        IntPtr set = SetupDiCreateDeviceInfoList(ref classGuid, IntPtr.Zero);
        if (set == IntPtr.Zero || set == (IntPtr)(-1))
            return "SetupDiCreateDeviceInfoList 失败 err=" + Marshal.GetLastWin32Error();

        try
        {
            var did = new SP_DEVINFO_DATA();
            did.cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA));

            if (!SetupDiCreateDeviceInfo(set, instanceName, ref classGuid, "LanRemote Virtual HID", IntPtr.Zero, DICD_GENERATE_ID, ref did))
                return "SetupDiCreateDeviceInfo 失败 err=" + Marshal.GetLastWin32Error();

            string multiSz = hardwareId + "\0\0";
            byte[] buf = System.Text.Encoding.Unicode.GetBytes(multiSz);

            if (!SetupDiSetDeviceRegistryProperty(set, ref did, SPDRP_HARDWAREID, buf, buf.Length))
                return "设置 HardwareID 失败 err=" + Marshal.GetLastWin32Error();

            if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, set, ref did))
                return "注册设备节点失败 err=" + Marshal.GetLastWin32Error();

            return "ok";
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    public static string Install(string hardwareId, string infPath)
    {
        bool reboot;
        if (!UpdateDriverForPlugAndPlayDevices(IntPtr.Zero, hardwareId, infPath, INSTALLFLAG_FORCE, out reboot))
            return "UpdateDriverForPlugAndPlayDevices 失败 err=" + Marshal.GetLastWin32Error();
        return "ok reboot=" + reboot;
    }
}
'@

function Ensure-RootDevice {
    param([string]$InstanceName, [string]$HardwareId)

    $existing = Get-PnpDevice -ErrorAction SilentlyContinue |
        Where-Object { $_.InstanceId -like "*$($InstanceName.ToUpper())*" }
    if ($existing) {
        Write-Host "    设备节点已存在：$($existing.InstanceId)"
        return @($existing)[0].InstanceId
    }

    $devgen = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\Tools' -Recurse -Filter devgen.exe -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($devgen) {
        Write-Host "    用 devgen 创建节点"
        & $devgen.FullName /add /bus ROOT /instance 1 /hardwareid $HardwareId | Out-Null
    }
    else {
        Write-Host "    没找到 devgen（未装 WDK），改用 SetupAPI 创建节点"
        if (-not ('RootDev' -as [type])) { Add-Type -TypeDefinition $setupApiSource }
        $r = [RootDev]::CreateNode($InstanceName, $HardwareId)
        if ($r -ne 'ok') { throw "创建 Root 设备节点失败：$r" }
    }

    Start-Sleep -Milliseconds 800
    $dev = Get-PnpDevice -ErrorAction SilentlyContinue |
        Where-Object { $_.InstanceId -like "*$($InstanceName.ToUpper())*" } |
        Select-Object -First 1
    if (-not $dev) { throw "设备节点创建后仍然找不到（$HardwareId）" }
    return $dev.InstanceId
}

# ---------------- 主流程 ----------------

$sb = Get-SecureBootState
$ts = Get-TestSigningState
$admin = Test-Admin

Write-Host "==== 环境检查 ====" -ForegroundColor Cyan
Write-Host ("  管理员           : {0}" -f $(if ($admin) { '是' } else { '否（必须提权）' }))
Write-Host ("  Secure Boot      : {0}" -f $(switch ($sb) { 1 { '开启 ← 必须先在 BIOS 里关掉' } 0 { '已关闭（正常）' } default { '读不到（可能是 legacy 启动）' } }))
Write-Host ("  testsigning      : {0}" -f $(if ($ts) { '已开启' } else { '未开启（本脚本会设置，重启后生效）' }))
Write-Host ("  驱动包           : {0}" -f $(if (Test-Path $inf) { $pkg } else { '缺失，先跑 pack-and-sign.ps1' }))

$sys = Join-Path $env:SystemRoot 'System32\drivers\LanRemoteVhid.sys'
Write-Host ("  已安装的驱动文件 : {0}" -f $(if (Test-Path $sys) { $sys } else { '未安装' }))

if ($CheckOnly) { Write-Host "`n(-CheckOnly：只检查，不安装)"; exit 0 }

if (-not $admin) { Write-Host "`n请以管理员身份重新运行。" -ForegroundColor Red; exit 1 }
if (-not (Test-Path $inf)) { Write-Host "`n找不到 $inf，先跑 pack-and-sign.ps1。" -ForegroundColor Red; exit 1 }
if ($sb -eq 1) {
    Write-Host "`n安全启动处于开启状态，测试签名驱动无法加载。" -ForegroundColor Red
    Write-Host "步骤：重启 → 进 BIOS/UEFI → Security/Boot 里把 Secure Boot 设为 Disabled → 保存退出 → 回 Windows 再运行本脚本。" -ForegroundColor Yellow
    exit 2
}

Write-Host "`n[1/5] 导入测试证书（受信任的根 + 受信任的发布者）"
Import-Certificate -FilePath $cer -CertStoreLocation 'Cert:\LocalMachine\Root' | Out-Null
Import-Certificate -FilePath $cer -CertStoreLocation 'Cert:\LocalMachine\TrustedPublisher' | Out-Null

Write-Host "[2/5] 打开测试签名"
if ($ts) {
    Write-Host "    已经开着，跳过"
}
else {
    bcdedit /set testsigning on | Out-Null
    Write-Host "    已设置，重启后生效" -ForegroundColor Yellow
}

Write-Host "[3/5] 创建 Root 设备节点 $hwid"
$instanceId = Ensure-RootDevice -InstanceName $instanceName -HardwareId $hwid
Write-Host "    InstanceId: $instanceId"

Write-Host "[4/5] 安装驱动包并绑定到设备"
pnputil /add-driver $inf /install | Out-Null
if (-not ('RootDev' -as [type])) { Add-Type -TypeDefinition $setupApiSource }
Write-Host ("    " + [RootDev]::Install($hwid, $inf))
pnputil /scan-devices | Out-Null

Write-Host "[5/5] 启动设备"
try { Enable-PnpDevice -InstanceId $instanceId -Confirm:$false -ErrorAction Stop | Out-Null } catch { }

Start-Sleep -Seconds 1
Write-Host "`n==== 当前状态 ====" -ForegroundColor Cyan
Get-PnpDevice -InstanceId $instanceId -ErrorAction SilentlyContinue |
    Select-Object Status, Class, FriendlyName, InstanceId | Format-List

$problem = (Get-PnpDeviceProperty -InstanceId $instanceId -KeyName 'DEVPKEY_Device_ProblemCode' -ErrorAction SilentlyContinue).Data
$svc = Get-Service $serviceName -ErrorAction SilentlyContinue
Write-Host ("  设备问题码 : {0}" -f $(if ($null -ne $problem) { $problem } else { '无' }))
Write-Host ("  服务状态   : {0}" -f $(if ($svc) { $svc.Status } else { '未创建' }))

$dev = Get-PnpDevice -InstanceId $instanceId -ErrorAction SilentlyContinue
Write-Host ""
if ($dev -and $dev.Status -eq 'OK' -and $svc -and $svc.Status -eq 'Running') {
    Write-Host "驱动已经活了。下一步跑靶子验证链路：" -ForegroundColor Green
    Write-Host "  tools\RawInputTarget\bin\Release\net8.0-windows\RawInputTarget.exe --seconds 20" -ForegroundColor Green
}
elseif (-not $ts) {
    Write-Host "设备起来了但驱动还没加载：testsigning 刚设置，重启一次后再运行本脚本。" -ForegroundColor Yellow
}
else {
    Write-Host "设备状态异常。" -ForegroundColor Yellow
    Write-Host "  问题码 52 = 签名不受信任 → 确认证书在 受信任的根，且 Secure Boot 已关" -ForegroundColor Yellow
    Write-Host "  问题码 37/39 = 驱动启动失败 → 查 C:\Windows\inf\setupapi.dev.log 里 LanRemoteVhid 段" -ForegroundColor Yellow
    Write-Host "  问题码 10 = 设备无法启动 → 多半是 KMDF 版本 / VHF 依赖，查系统事件日志" -ForegroundColor Yellow
}