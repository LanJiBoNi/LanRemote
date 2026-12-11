# 打包 + 自签名 LanRemote 虚拟 HID 驱动（测试签名，需目标机开 testsigning）
$ErrorActionPreference = 'Stop'
$src = $PSScriptRoot
$out = Join-Path $src 'out'
$pkg = Join-Path $src 'pkg'
New-Item -ItemType Directory -Force -Path $pkg | Out-Null

Copy-Item (Join-Path $out 'LanRemoteVhid.sys') $pkg -Force
Copy-Item (Join-Path $src 'LanRemoteVhid.inf') $pkg -Force

$inf2cat = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x86\Inf2Cat.exe'
$signtool = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\signtool.exe'

$pfx = Join-Path $pkg 'LanRemoteTest.pfx'
$cer = Join-Path $pkg 'LanRemoteTest.cer'
$pwd = 'lanremote'

# 1) 测试证书。New-SelfSignedCertificate 在部分机器上会报 NTE_PROV_TYPE_NOT_DEF，
#    所以失败时退回 .NET CertificateRequest 直接生成，两条路产出的东西等价。
$cert = $null
try {
    $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=LanRemote Test Signing' `
        -KeyExportPolicy Exportable -KeyLength 2048 -KeyAlgorithm RSA -HashAlgorithm SHA256 `
        -CertStoreLocation 'Cert:\CurrentUser\My' -NotAfter (Get-Date).AddYears(5) -ErrorAction Stop
}
catch {
    Write-Host "New-SelfSignedCertificate 不可用（$($_.Exception.Message)），改用 CertificateRequest" -ForegroundColor Yellow
    $rsa = [System.Security.Cryptography.RSA]::Create(2048)
    $req = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new(
        'CN=LanRemote Test Signing', $rsa,
        [System.Security.Cryptography.HashAlgorithmName]::SHA256,
        [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $cert = $req.CreateSelfSigned([DateTimeOffset]::Now.AddDays(-1), [DateTimeOffset]::Now.AddYears(5))
}

$certBytes = $cert.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Pfx, $pwd)
[System.IO.File]::WriteAllBytes($pfx, $certBytes)
Export-Certificate -Cert $cert -FilePath $cer -Force | Out-Null
"证书指纹: $($cert.Thumbprint)"

# 2) 生成目录文件（.cat）
& $inf2cat "/driver:$pkg" /os:10_X64,10_NI_X64 /verbose 2>&1 | Select-Object -Last 4
$cat = Get-ChildItem $pkg -Filter *.cat | Select-Object -First 1
if (-not $cat) { throw "Inf2Cat 没有生成 .cat" }

# 3) 签名 .sys 和 .cat（测试证书没有时间戳服务，不加 /tr）
& $signtool sign /fd SHA256 /f $pfx /p $pwd /v (Join-Path $pkg 'LanRemoteVhid.sys') 2>&1 | Select-Object -Last 3
& $signtool sign /fd SHA256 /f $pfx /p $pwd /v $cat.FullName 2>&1 | Select-Object -Last 3

"=== pkg 内容 ==="
Get-ChildItem $pkg | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize