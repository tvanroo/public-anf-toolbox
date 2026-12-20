# Run from a signed release directory on a Windows admin workstation.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$HostJson,
      [Parameter(Mandatory)][string]$OutputDirectory,
      [string]$IntuneWinAppUtil,[string]$PilotGpo)
$ErrorActionPreference='Stop'
$source=Join-Path $OutputDirectory 'Host'
New-Item $source -ItemType Directory -Force | Out-Null
foreach($name in 'Install-Host.ps1','AnfProfileSync.exe'){
    $file=Join-Path $PSScriptRoot $name
    if((Get-AuthenticodeSignature $file).Status -ne 'Valid'){throw "Unsigned $name"}
    Copy-Item $file $source
}
Copy-Item -LiteralPath $HostJson -Destination (Join-Path $source 'host.json')
if($IntuneWinAppUtil){
    & $IntuneWinAppUtil -c $source -s Install-Host.ps1 -o $OutputDirectory -q
    if($LASTEXITCODE){throw 'Intune package failed'}
}
if($PilotGpo){
    Import-Module GroupPolicy
    Backup-GPO -Name $PilotGpo -Path $OutputDirectory -Comment 'ANF Profile Sync startup policy'
}
