#Requires -RunAsAdministrator
[CmdletBinding()]
param([switch]$RunNow)
$ErrorActionPreference='Stop'
$target=Join-Path $env:ProgramFiles 'ANF Profile Sync'
$expected=Join-Path $PSScriptRoot 'host.json'
$actual=Join-Path $target 'host.json'
if ((Get-FileHash $expected).Hash -ne (Get-FileHash $actual).Hash) {throw 'Wrong controller, package or version. Redeploy the intended kit.'}
$settings=Get-Content $actual -Raw|ConvertFrom-Json
$exe=Join-Path $target 'AnfProfileSync.exe'
if ((Get-FileHash $exe).Hash -ne (Get-FileHash (Join-Path $PSScriptRoot 'AnfProfileSync.exe')).Hash -or (Get-AuthenticodeSignature $exe).Status -ne 'Valid') {throw 'Helper mismatch'}
$task=Get-ScheduledTask -TaskName 'ANF Profile Sync'
if ($task.Actions.Execute -ne $exe -or $task.State -eq 'Disabled' -or $task.Principal.UserId -notin 'SYSTEM','S-1-5-18','NT AUTHORITY\SYSTEM') {throw 'Incorrect task action, state or identity'}
if ($RunNow) {
    $before=($task|Get-ScheduledTaskInfo).LastRunTime
    Start-ScheduledTask -InputObject $task
    $stop=(Get-Date).AddMinutes(3)
    do {
        Start-Sleep 2
        $task=Get-ScheduledTask -TaskName 'ANF Profile Sync'
        $info=$task|Get-ScheduledTaskInfo
        if ((Get-Date) -gt $stop) {throw 'No new completed check. Inspect Task Scheduler.'}
    } while ($info.LastRunTime -le $before -or $task.State -eq 'Running')
}
$info=$task|Get-ScheduledTaskInfo
if ($info.LastTaskResult -or $info.LastRunTime -lt (Get-Date).AddMinutes(-45)) {throw 'Check Application source ANFProfileSync for failure or stale run.'}
$key=Get-Item 'HKLM:\SOFTWARE\FSLogix\Profiles'
$value=$key.GetValue('VHDLocations')
$paths=if ($value -is [string]) {$value.Split(';')} else {$value}
$sha=[Security.Cryptography.SHA256]::Create()
$digest=[BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($paths -join [char]0).ToUpperInvariant()))).Replace('-','')
if ($settings.AuditOnly) {
    $e=Get-WinEvent -FilterHashtable @{LogName='Application';ProviderName='ANFProfileSync';Id=1110;StartTime=$info.LastRunTime.AddSeconds(-2)} -MaxEvents 1
    if (!$e.Message.Contains($settings.Deployment) -or $digest -ne $settings.Baseline) {throw 'No matching pilot event or registry drift'}
} else {
    $receipt=(Get-Item HKLM:\SOFTWARE\ANFProfileSync).GetValue("Last-$($settings.Scope)") | ConvertFrom-Json
    if (!$receipt -or $receipt.Digest -ne $digest -or $receipt.Result -notin 'repaired','verified' -or [datetimeoffset]$receipt.At -lt [datetimeoffset]::UtcNow.AddMinutes(-45)) {throw 'Missing, stale or mismatched receipt'}
}
[pscustomobject]@{HostName=$env:COMPUTERNAME;Controller=$settings.Endpoint;Deployment=$settings.Deployment;AuditOnly=$settings.AuditOnly;Revision=$receipt.Revision;RegistryDigest=$digest;LastRun=$info.LastRunTime;Result='Local checks passed. Confirm controller receipt.'}
