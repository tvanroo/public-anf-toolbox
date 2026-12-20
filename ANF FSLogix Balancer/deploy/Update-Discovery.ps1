#Requires -RunAsAdministrator
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Package)
$ErrorActionPreference='Stop'
$folder=Join-Path $env:ProgramFiles 'ANF Balancer'
$file=Join-Path $folder 'AnfBalancer.exe'
$boot=Get-Content (Join-Path $folder service.json) -Raw|ConvertFrom-Json
if (!$boot.LocalDiscovery) {throw 'This update targets only discovery pilots.'}
$old=(Get-FileHash $file).Hash
if ($old -notin 'BAE8B676FD3928E2ECC6CA49E8C0CB6C9CF09745314F1BE6C00BC4B46E494208','3DAC08E2849D4D3F4FBAF4917C197B1981D5333C29279A132463500461A9CAE4','9CD2DD69EA58662ECFC7ED903E379AC1CB3C41FFD13FC6F9200B7E30C6B7D5F9','DE10AF374D942631EBB61073FD5FAE6632B3807FDC45B83B3B4EDF11F0BEECCB','C639FC76EEEFB58137E05E1DDF14BE8246D15504AF6D47501E191383F9DEEE4C','02B2205A1314C274AEC8B13724C7EA891C7BA3CB61FABB8CB03611F08612F7EB') {throw 'Unexpected installation. No changes made.'}
$svc=Get-CimInstance Win32_Service -Filter "Name='AnfBalancer'"
if ($svc.PathName -ne ('"'+$file+'" --service') -or $svc.State -ne 'Running') {throw 'Expected the running discovery service at the default location'}
$run=[guid]::NewGuid().ToString('N')
$stage=Join-Path $folder "$run.exe"
$backup="$file.$run.backup"
Copy-Item -LiteralPath $Package -Destination $stage
$sig=Get-AuthenticodeSignature $stage
if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.GetNameInfo('SimpleName',$false) -ne 'vanRoojen LLC' -or (Get-FileHash $stage).Hash -ne (Get-FileHash $Package).Hash) {throw 'Unsigned or unexpected release'}
function Log-Update([string]$detail) {
    Write-EventLog -LogName Application -Source 'ANF.FSLogixBalancer' -EventId 1020 -EntryType Information -Message "$env:USERDOMAIN\$env:USERNAME | $detail | Run=$run"
}
Log-Update "Requested discovery update. Prior digest $old. New digest $((Get-FileHash $stage).Hash)"
$switched=$false
try {
    Stop-Service AnfBalancer
    [IO.File]::Replace($stage,$file,$backup)
    $switched=$true
    Start-Service AnfBalancer
    Start-Sleep 6
    if ((Get-Service AnfBalancer).Status -ne 'Running') {throw 'Startup failed'}
    Log-Update "Service running with updated executable. Preserved $backup"
} catch {
    if ($switched) {
        Stop-Service AnfBalancer -ErrorAction SilentlyContinue
        [IO.File]::Replace($backup,$file,"$stage.failed")
    }
    if ((Get-Service AnfBalancer).Status -ne 'Running') {Start-Service AnfBalancer}
    Log-Update 'Update failed. Previous executable retained.'
    throw
}
