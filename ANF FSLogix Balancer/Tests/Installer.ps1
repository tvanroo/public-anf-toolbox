# Exercise parameter binding and local settings without changing the machine.
$ErrorActionPreference='Stop'
$source=Get-Content (Join-Path $PSScriptRoot ../deploy/Install-Controller.ps1) -Raw
$params=$source.Substring($source.IndexOf('[CmdletBinding()]'),$source.IndexOf('$ErrorActionPreference')-$source.IndexOf('[CmdletBinding()]'))
$local=$source.Substring($source.IndexOf("    `$endpoint=''")).Split('}')[0]
$object=($source -split '\r?\n' | Where-Object { $_.StartsWith('@{Endpoint=') }).Split('|')[0]
$body=[scriptblock]::Create($params+'if($LocalDiscovery){'+$local+'}'+$object)
$test=& $body -LocalDiscovery -ServiceAccount 'TEST\svc-test'
if (!$test.LocalDiscovery -or $test.Thumbprint -cne '' -or $test.Endpoint -cne '') {throw 'Local failure'}
try { & $body -ServiceAccount 'TEST\svc-test' -DnsName 'test.example' -Thumbprint 'bad'; throw 'Bad thumbprint permitted' } catch [Management.Automation.ParameterBindingException] {}
'Installer parameter checks passed'
