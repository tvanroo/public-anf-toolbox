#Requires -RunAsAdministrator
[CmdletBinding()]
param([switch]$Uninstall)
$ErrorActionPreference='Stop'
$target=Join-Path $env:ProgramFiles 'ANF Profile Sync'
$name='ANF Profile Sync'
if($Uninstall){
    if(Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue){
        Unregister-ScheduledTask -TaskName $name -Confirm:$false
    }
    foreach($item in 'AnfProfileSync.exe','host.json'){
        $file=Join-Path $target $item
        if(Test-Path -LiteralPath $file){Remove-Item -LiteralPath $file}
    }
    Remove-ItemProperty HKLM:\SOFTWARE\ANFProfileSync -Name Package -ErrorAction SilentlyContinue
    return
}
$source=Join-Path $PSScriptRoot 'AnfProfileSync.exe'
$config=Join-Path $PSScriptRoot 'host.json'
if((Get-AuthenticodeSignature $source).Status -ne 'Valid'){throw 'Invalid helper signature'}
$settings=Get-Content $config -Raw | ConvertFrom-Json
if(!$settings.PublicKey -or !$settings.Roots -or $settings.Endpoint -notlike 'https://*'){throw 'Invalid policy configuration'}
if ($settings.Audience -and "$env:COMPUTERNAME$" -notin @($settings.Audience | ForEach-Object { $_.Split('\')[-1] })) {throw 'Outside exported audience'}
$old=Join-Path $target 'host.json'
if (Test-Path $old) {
    $prior=Get-Content $old -Raw|ConvertFrom-Json
    if ($settings.AuditOnly -and !$prior.AuditOnly) {throw 'An audit package cannot replace live policy'}
    if ($prior.Scope -ne $settings.Scope -or $prior.Endpoint -ne $settings.Endpoint) {throw 'Different installation. Review scope first.'}
}
New-Item -ItemType Directory -Path $target -Force | Out-Null
Copy-Item -LiteralPath $source,$config -Destination $target -Force
if(![Diagnostics.EventLog]::SourceExists('ANFProfileSync')){New-EventLog -LogName Application -Source 'ANFProfileSync'}
$triggers=@(
    New-ScheduledTaskTrigger -AtStartup -RandomDelay (New-TimeSpan -Minutes 2)
    New-ScheduledTaskTrigger -Once -At (Get-Date).AddSeconds((Get-Random -Minimum 10 -Maximum 120)) -RepetitionInterval (New-TimeSpan -Minutes 15)
)
$action=New-ScheduledTaskAction -Execute (Join-Path $target 'AnfProfileSync.exe')
$opts=New-ScheduledTaskSettingsSet -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 3)
Register-ScheduledTask -TaskName $name -User SYSTEM -RunLevel Highest -Action $action -Trigger $triggers -Settings $opts -Force | Out-Null

if ($settings.Deployment) {
    $state='HKLM:\SOFTWARE\ANFProfileSync'
    if (!(Test-Path $state)){New-Item $state -Force |Out-Null}
    New-ItemProperty -Path $state -Name Package -Value (Get-FileHash $config).Hash -PropertyType String -Force |Out-Null
}
Start-ScheduledTask -TaskName $name
