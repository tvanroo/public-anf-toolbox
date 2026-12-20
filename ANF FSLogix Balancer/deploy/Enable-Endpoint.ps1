#Requires -RunAsAdministrator
[CmdletBinding()]
param([Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9.-]+$')][string]$DnsName,
      [ValidatePattern('^[A-Fa-f0-9]{40}$')][string]$Existing,
      [ValidateRange(1024,65535)][int]$Port=8443)
$ErrorActionPreference='Stop'
$base=Join-Path $env:ProgramFiles 'ANF Balancer'
$file=Join-Path $base service.json
$config=Get-Content $file -Raw|ConvertFrom-Json
if (!$config.LocalDiscovery -or $config.Endpoint) {throw 'Existing listener configuration. No changes made.'}
$svc=Get-CimInstance Win32_Service -Filter "Name='AnfBalancer'"
if (!$svc -or $svc.State -ne 'Running' -or $svc.StartName -notmatch '^[A-Za-z0-9._-]+\\[A-Za-z0-9._$-]+$') {throw 'Check service identity and startup'}
if ($DnsName -ne [Net.Dns]::GetHostEntry($env:COMPUTERNAME).HostName) {throw 'Use the controller FQDN'}
if (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue) {throw 'Port already in use'}
$url="https://${DnsName}:$Port/anf/"
if ($Existing) {
    $cert=Get-Item "Cert:\LocalMachine\My\$Existing"
} else {
    $cert=New-SelfSignedCertificate -DnsName $DnsName -Type SSLServerAuthentication -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 -KeyExportPolicy NonExportable -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddDays(365) -FriendlyName 'ANF Balancer pilot TLS'
}
if (!$cert.HasPrivateKey -or $cert.NotBefore -gt (Get-Date) -or $cert.NotAfter -lt (Get-Date).AddDays(30) -or
    $DnsName -notin $cert.DnsNameList.Unicode -or '1.3.6.1.5.5.7.3.1' -notin @($cert.Extensions | Where-Object { $_.Oid.Value -eq '2.5.29.37' } | ForEach-Object { $_.EnhancedKeyUsages.Value })) {throw 'Select a current RSA server certificate for the controller DNS name'}
$rsa=[System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
if ($rsa -isnot [Security.Cryptography.RSACng] -or $rsa.KeySize -lt 2048) {throw 'A machine RSA software KSP key is required'}
$keyPath=Join-Path "$env:ProgramData\Microsoft\Crypto\Keys" $rsa.Key.UniqueName
$acl=Get-Acl $keyPath
$prior=$acl.Sddl
$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($svc.StartName,'Read','Allow'))
$thumb=$cert.Thumbprint
$backup=$file+'.before-https'
if (Test-Path $backup) {throw 'Review previous setup backup'}
$bound=$reserved=$changed=$granted=$false
try {
    & netsh.exe http add urlacl "url=$url" "user=$($svc.StartName)"
    if ($LASTEXITCODE) {throw 'URL reservation failed'}
    $reserved=$true
    & netsh.exe http add sslcert "hostnameport=${DnsName}:$Port" "certhash=$thumb" certstorename=MY 'appid={8c9585e8-bb93-4165-b3c8-a5b8521c390e}'
    if ($LASTEXITCODE) {throw 'TLS binding failed'}
    $bound=$true
    Set-Acl $keyPath $acl
    $granted=$true
    $config.Endpoint=$url
    $config.Thumbprint=$thumb
    $config|ConvertTo-Json|Set-Content "$file.new" -Encoding UTF8
    [IO.File]::Replace("$file.new",$file,$backup)
    $changed=$true
    Restart-Service AnfBalancer
    Start-Sleep 4
    if ((Get-Service AnfBalancer).Status -ne 'Running' -or !(Get-NetTCPConnection -LocalPort $Port -State Listen -EA 0)) {throw 'Listener failed startup'}
    Write-Output "Discovery endpoint $url, certificate $thumb. Discovery lock retained."
} catch {
    if ($changed) {Copy-Item $backup $file -Force}
    if ($bound) {& netsh.exe http delete sslcert "hostnameport=${DnsName}:$Port"}
    if ($reserved) {& netsh.exe http delete urlacl "url=$url"}
    if ($granted) {$acl.SetSecurityDescriptorSddlForm($prior);Set-Acl $keyPath $acl}
    if ($changed) {Restart-Service AnfBalancer}
    throw
}
