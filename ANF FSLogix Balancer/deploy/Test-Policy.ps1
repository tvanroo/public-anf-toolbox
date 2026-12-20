#Requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory)][string[]]$Expected,[int]$MaxMinutes=45)
$ErrorActionPreference='Stop'
$key=[Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine','Registry64').OpenSubKey('SOFTWARE\FSLogix\Profiles')
if(!$key){throw 'Missing FSLogix machine configuration'}
$actual=@($key.GetValue('VHDLocations'))
if($key.GetValueKind('VHDLocations') -eq 'String'){$actual=@($actual[0].Split(';'))}
$matchesOrder=$actual.Count -eq $Expected.Count
for($i=0; $i -lt $Expected.Count; $i++){
    if($actual[$i] -ne $Expected[$i]){$matchesOrder=$false}
}
$task=Get-ScheduledTask -TaskName 'ANF Profile Sync'
$info=$task | Get-ScheduledTaskInfo
$fresh=$info.LastRunTime -gt (Get-Date).AddMinutes(-$MaxMinutes)
[pscustomobject]@{OrderMatches=$matchesOrder;LastTaskResult=$info.LastTaskResult;TaskEnabled=$task.State -ne 'Disabled';Recent=$fresh}
if(!$matchesOrder -or !$fresh -or $info.LastTaskResult -ne 0 -or $task.State -eq 'Disabled'){throw 'Check the ANF Profile Sync task or the competing host policy.'}
