#Requires -RunAsAdministrator
[CmdletBinding()]
param(
 [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9.-]+\\[A-Za-z0-9._$-]+$')][string]$ServiceAccount,
 [Parameter(Mandatory,ParameterSetName="Https")][ValidatePattern('^[a-zA-Z0-9.-]+$')][string]$DnsName,
 [Parameter(Mandatory,ParameterSetName="Https")][ValidatePattern('^[0-9a-fA-F]{40}$')][string]$Thumbprint,
 [Parameter(Mandatory,ParameterSetName="Local")][switch]$LocalDiscovery,
 [ValidateRange(1024,65535)][int]$Port=8443
)
$ErrorActionPreference='Stop'
function Grant-BalancerLogon([string]$AccountSid) {
    if (-not ('AnfLab.Rights' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
namespace AnfLab {
 public static class Rights {
  [StructLayout(LayoutKind.Sequential)]
  struct Attributes { public int Length; public IntPtr Root, Name; public int Flags; public IntPtr Descriptor, Quality; }
  [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
  struct Unicode { public ushort Length, MaximumLength; [MarshalAs(UnmanagedType.LPWStr)] public string Buffer; }
  [DllImport("advapi32.dll")] static extern uint LsaOpenPolicy(IntPtr system, ref Attributes attrs, uint access, out IntPtr handle);
  [DllImport("advapi32.dll")] static extern uint LsaAddAccountRights(IntPtr handle, byte[] sid, ref Unicode rights, uint count);
  [DllImport("advapi32.dll")] static extern uint LsaClose(IntPtr handle);
  [DllImport("advapi32.dll")] static extern int LsaNtStatusToWinError(uint status);
  static void Check(uint status) { if(status!=0) throw new Win32Exception(LsaNtStatusToWinError(status)); }
  public static void GrantServiceLogon(string sid) {
   var id=new SecurityIdentifier(sid);
   byte[] bytes=new byte[id.BinaryLength]; id.GetBinaryForm(bytes,0);
   var attrs=new Attributes { Length=Marshal.SizeOf(typeof(Attributes)) };
   IntPtr policy;
   Check(LsaOpenPolicy(IntPtr.Zero,ref attrs,0x810,out policy));
   try {
    const string name="SeServiceLogonRight";
    var right=new Unicode { Length=(ushort)(name.Length*2), MaximumLength=(ushort)(name.Length*2+2), Buffer=name };
    Check(LsaAddAccountRights(policy,bytes,ref right,1));
   } finally { LsaClose(policy); }
  }
 }
}
'@
    }
    [AnfLab.Rights]::GrantServiceLogon($AccountSid)
}
function Invoke-Checked {
    param([string]$File,[string[]]$Arguments)
    & $File @Arguments
    if($LASTEXITCODE -ne 0){throw "$File failed ($LASTEXITCODE)"}
}
if(!(Get-CimInstance Win32_ComputerSystem).PartOfDomain){throw 'Requires a domain-joined Azure VM'}
$metadata=Invoke-RestMethod -Headers @{Metadata='true'} -Uri 'http://169.254.169.254/metadata/instance/compute?api-version=2021-02-01' -TimeoutSec 5
if(!$metadata.vmId){throw 'Azure VM identity missing'}
if(Get-Service -Name AnfBalancer -ErrorAction SilentlyContinue){throw 'Existing installation. Preserve its state and use the upgrade procedure.'}
$exe=Join-Path $PSScriptRoot 'AnfBalancer.exe'
if((Get-AuthenticodeSignature $exe).Status -ne 'Valid'){throw 'Controller must be signed by a trusted publisher'}
$account=[System.Security.Principal.NTAccount]::new($ServiceAccount)
$sid=$account.Translate([System.Security.Principal.SecurityIdentifier]).Value
if($LocalDiscovery){
    if(!(Test-ComputerSecureChannel)){throw 'Check the VM domain trust'}
    if($ServiceAccount.EndsWith('$') -and (Get-Command Test-ADServiceAccount -ErrorAction SilentlyContinue)){
        if(!(Test-ADServiceAccount -Identity ($ServiceAccount.Split('\')[-1].TrimEnd('$')))){throw 'Check gMSA password retrieval for this VM'}
    }
    $endpoint=''
}else{
$cert=Get-Item "Cert:\LocalMachine\My\$Thumbprint"
if(!$ServiceAccount.EndsWith('$')){
    Write-Output "In ANF Active Directory connections, Administrators, add this same-domain sAMAccountName without the domain prefix: $($ServiceAccount.Split('\')[-1])"
    Write-Output "If the existing list is OpsTeam, the result is OpsTeam,$($ServiceAccount.Split('\')[-1])"
}else{
    Write-Output 'Verify membership and effective SMB rights through a dedicated AD security group for this gMSA.'
}
if(!$cert.HasPrivateKey -or $cert.NotAfter -lt (Get-Date)){throw 'A current RSA certificate with private key is required'}
$endpoint="https://${DnsName}:$Port/anf/"
}
$base=Join-Path $env:ProgramFiles 'ANF Balancer'
$data=Join-Path $env:ProgramData 'AnfBalancer'
if((Test-Path $base) -or (Test-Path $data)){throw 'Existing files. Inspect and preserve state before installing.'}
if(!$ServiceAccount.EndsWith('$')){
    $credential=Get-Credential -UserName $ServiceAccount -Message 'Windows service identity'
    if($credential.UserName -ne $ServiceAccount){throw 'Unexpected account'}
}
New-Item $base,$data -ItemType Directory -Force | Out-Null
Invoke-Checked icacls.exe @($data,'/inheritance:r','/grant:r','*S-1-5-18:(OI)(CI)F','*S-1-5-32-544:(OI)(CI)F',"*${sid}:(OI)(CI)M")
Copy-Item $exe $base
$installed=Join-Path $base 'AnfBalancer.exe'
if((Get-AuthenticodeSignature $installed).Status -ne 'Valid' -or (Get-FileHash $installed).Hash -ne (Get-FileHash $exe).Hash){throw 'Installed executable failed verification'}
@{Endpoint=$endpoint; Thumbprint=[string]$Thumbprint; LocalDiscovery=[bool]$LocalDiscovery} | ConvertTo-Json | Set-Content (Join-Path $base 'service.json') -Encoding UTF8
if(![Diagnostics.EventLog]::SourceExists('ANF.FSLogixBalancer')){New-EventLog -LogName Application -Source 'ANF.FSLogixBalancer'}
if(!$LocalDiscovery){
Invoke-Checked netsh.exe @('http','add','urlacl',"url=$endpoint","user=$ServiceAccount")
Invoke-Checked netsh.exe @('http','add','sslcert',"hostnameport=${DnsName}:$Port","certhash=$Thumbprint",'certstorename=MY','appid={8c9585e8-bb93-4165-b3c8-a5b8521c390e}')
}
$bin='"'+(Join-Path $base 'AnfBalancer.exe')+'" --service'
if($ServiceAccount.EndsWith('$')){
    Invoke-Checked sc.exe @('create','AnfBalancer','binPath=',$bin,'obj=',$ServiceAccount,'start=','delayed-auto')
}else{
    New-Service -Name AnfBalancer -BinaryPathName $bin -Credential $credential -StartupType Automatic | Out-Null
}
Grant-BalancerLogon $sid
Invoke-Checked sc.exe @('failure','AnfBalancer','reset=','86400','actions=','restart/60000/restart/120000/restart/300000')
Start-Service AnfBalancer
try {
    $link=Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory')) 'ANF FSLogix Balancer.lnk'
    $shortcut=(New-Object -ComObject WScript.Shell).CreateShortcut($link)
    $shortcut.TargetPath=Join-Path $base 'AnfBalancer.exe'
    $shortcut.WorkingDirectory=$base
    $shortcut.IconLocation="$base\AnfBalancer.exe,0"
    $shortcut.Description='Open the installed balancing and migration console'
    $shortcut.Save()
} catch { Write-Warning "Desktop shortcut unavailable. Open $base\AnfBalancer.exe." }
Write-Output "Controller installed. Open ANF FSLogix Balancer from the desktop. Endpoint $endpoint"
Write-Output "Resolved service identity $ServiceAccount"
