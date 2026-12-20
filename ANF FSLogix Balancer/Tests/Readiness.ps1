# Offline regression checks for the packaged host and console.
param([Parameter(Mandatory)][string]$RuntimeConfig)
$ErrorActionPreference='Stop'
$runtime=Get-Content -LiteralPath $RuntimeConfig -Raw|ConvertFrom-Json
if($runtime.runtimeOptions.configProperties.'System.Net.Http.UsePortInSpn' -isnot [bool] -or
   !$runtime.runtimeOptions.configProperties.'System.Net.Http.UsePortInSpn'){throw 'Host requires port-specific Kerberos'}
$src=Get-Content (Join-Path $PSScriptRoot ../Controller/AccessPanel.cs) -Raw
$check=[regex]::Match($src,'(?s)const string script="""(.*?)"""')
if(!$check.Success){throw 'Missing SPN preflight'}
$null=[scriptblock]::Create($check.Groups[1].Value)
foreach($file in 'Update-Discovery.ps1','Enable-Endpoint.ps1','Test-Deployment.ps1'){
    $null=[scriptblock]::Create((Get-Content (Join-Path $PSScriptRoot "../deploy/$file") -Raw))
}
'Port-specific runtime configuration and setup script syntax verified'
