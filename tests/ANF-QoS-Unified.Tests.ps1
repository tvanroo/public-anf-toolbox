#!/usr/bin/env pwsh
$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot
$runbook = Join-Path $root 'ANF QoS/ANF-QoS-Autoscale.ps1'
$parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($runbook, [ref]$null, [ref]$parseErrors)
if ($parseErrors) { throw ($parseErrors -join "`n") }

function Assert-Equal($Actual, $Expected, $Message) {
    if ($Actual -ne $Expected) { throw "$Message Expected '$Expected', received '$Actual'." }
}

foreach ($definition in $ast.EndBlock.Statements | Where-Object { $_ -is [System.Management.Automation.Language.FunctionDefinitionAst] }) {
    . ([scriptblock]::Create($definition.Extent.Text))
}

$modes = [ordered]@{ 'Self Leveling' = 'SelfLeveling'; Performance = 'Performance'; 'Mimic Auto' = 'MimicAuto'; 'Volume Equity' = 'VolumeEquity' }
$template = Get-Content (Join-Path $root 'ANF QoS/deploy/azuredeploy.json') -Raw | ConvertFrom-Json -AsHashtable
Assert-Equal $template.parameters.enablePoolScaling.defaultValue 'No' 'Pool scaling must be opt-in.'
Assert-Equal $template.parameters.testMode.defaultValue 'Yes' 'First deployment must preview.'
Assert-Equal $template.variables.runbookName 'ANF-QoS-Autoscale' 'Runbook name must be mode neutral.'
foreach ($entry in $modes.GetEnumerator()) {
    $folder = Join-Path $root "ANF QoS $($entry.Key)"
    foreach ($file in 'azuredeploy.json', 'azuredeploy-gov.json') {
        $preset = Get-Content (Join-Path $folder "deploy/$file") -Raw | ConvertFrom-Json -AsHashtable
        Assert-Equal $preset.parameters.mode.defaultValue $entry.Value 'Wrong mode preset.'
        Assert-Equal $preset.resources.Count 1 'A preset should contain one linked deployment.'
        $linked = $preset.resources[0].properties
        Assert-Equal $linked.templateLink.uri 'https://raw.githubusercontent.com/tvanroo/public-anf-toolbox/main/ANF%20QoS/deploy/azuredeploy.json' 'Preset must share one template.'
        Assert-Equal $linked.parameters.Count $template.parameters.Count 'Forward all shared parameters.'
        foreach ($key in $template.parameters.Keys) {
            Assert-Equal $linked.parameters[$key].value "[parameters('$key')]" 'Incorrect parameter forwarding.'
        }
    }
}

$minimumThroughputPerVolume = 1
$levelingAgressionPercent = 10
$throughputLimitMetricAllowance = 0
$bytesPerTiB = 1TB
$minimumFslPoolThroughputMibps = 128
$postShrinkPercent = 75
$volumes = @(
    [pscustomobject]@{ VolumeId = 'a'; ShortName = 'a'; CurrentThroughputMibps = 50; SizeGiB = 100; ThroughputMetric = 10; ThroughputLimitMetric = 0; CleanLastNFullDays = $true }
    [pscustomobject]@{ VolumeId = 'b'; ShortName = 'b'; CurrentThroughputMibps = 50; SizeGiB = 300; ThroughputMetric = 10; ThroughputLimitMetric = 0; CleanLastNFullDays = $true }
)
foreach ($mode in $modes.Values) {
    $allocation = @(Get-AnfModePlan -Mode $mode -Volumes $volumes -Budget 100)
    Assert-Equal ($allocation | Measure-Object NewThroughputMibps -Sum).Sum 100 "$mode must allocate the budget."
    Assert-Equal $allocation.Count 2 "$mode must allocate to both volumes."
}

$mode = 'VolumeEquity'
$pool = [pscustomobject]@{ Id = '/pool'; ServiceLevel = 'Ultra'; Size = 4TB }
$inputs = @([pscustomobject]@{ VolumeId = 'a'; ShortName = 'a'; CurrentThroughputMibps = 512; SizeGiB = 2048; CleanLastNFullDays = $true })
$all = @([pscustomobject]@{ UsageThreshold = 2TB; Raw = @{ properties = @{ networkFeatures = 'Standard' } } })
$request = @{ Pool = $pool; AllVolumes = $all; Inputs = $inputs; Budget = 512; Reserved = 0 }
$poolCeilings = @{}
Assert-Equal (Get-AnfResizeCandidate @request -GrowFor @('a')) $null 'Growth requires a ceiling.'
$poolCeilings['/pool'] = 5
$growth = Get-AnfResizeCandidate @request -GrowFor @('a')
Assert-Equal $growth.Budget 640 'Ultra growth must add 128 MiB/s.'
Assert-Equal $growth.SizeBytes 5TB 'Classic growth must use whole TiB.'
$history = [pscustomobject]@{ Volume = @{ a = @{ Peak = 300 } }; PoolThroughput = @{ 0 = 300 } }
Assert-Equal (Get-AnfResizeCandidate @request -ShrinkTelemetry $history) $null 'Oversized shrink step must hold.'
$history.Volume.a.Peak = 240
$history.PoolThroughput[0] = 240
$shrink = Get-AnfResizeCandidate @request -ShrinkTelemetry $history
Assert-Equal $shrink.Budget 384 'The next safe classic step must pass.'
Assert-Equal $shrink.SizeBytes 3TB 'Classic shrink must use whole TiB.'
$all[0].Raw.properties.networkFeatures = 'Basic'
Assert-Equal (Get-AnfResizeCandidate @request -ShrinkTelemetry $history) $null 'Basic networking must keep the classic floor.'
$pool.ServiceLevel = 'Flexible'
$poolCeilings['/pool'] = 550
$growth = Get-AnfResizeCandidate @request -GrowFor @('a')
Assert-Equal $growth.Budget 550 'FSL must honor the configured MiB/s ceiling.'
Assert-Equal $growth.SizeBytes 4TB 'FSL resize must preserve storage capacity.'

Write-Output 'Unified QoS deployment and allocator checks passed.'

# Execute the runbook entry point with the Azure transport mocked. Keep parsing,
# policy dispatch, telemetry, shadow evaluation and Test Mode in the real path.
$fixture = [pscustomobject]@{
    Pool = '/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg/providers/Microsoft.NetApp/netAppAccounts/anf/capacityPools/pool'
    Writes = [System.Collections.Generic.List[string]]::new()
}
function Import-Module {}
function Get-Module { @{ Version = 'test' } }
function Disable-AzContextAutosave {}
function Get-AzContext { @{ Account = @{ Id = 'test' }; Tenant = @{ Id = 'test' } } }
function Set-AzContext {}
$transport = @'
function Invoke-AnfArmJson {
    param($Method, $ResourceId, $ApiVersion, $QueryString, $BodyJson)
    if ($Method -ne 'GET') {
        $fixture.Writes.Add("$Method $ResourceId")
        throw 'The preview attempted an Azure write.'
    }
    if ($ResourceId -match 'insights/metrics$') {
        $range = [uri]::UnescapeDataString(($QueryString -split '&' | Where-Object { $_ -like 'timespan=*' }).Substring(9)) -split '/'
        $start = ([datetimeoffset]$range[0]).UtcDateTime
        $end = ([datetimeoffset]$range[1]).UtcDateTime
        $high = $ResourceId -like '*/volumes/active/*'
        $reading = if ($QueryString -like '*metricnames=TotalThroughput*') {
            if ($high) { 20MB } else { 1MB }
        } elseif ($high) { 1 } else { 0 }
        $minutes = if ($QueryString -like '*interval=PT1H*') { 60 } else { 5 }
        $data = @(for ($time = $start; $time -lt $end; $time = $time.AddMinutes($minutes)) {
            @{ timeStamp = $time.ToString('o'); average = $reading }
        })
        return @{ value = @(@{ timeseries = @(@{ data = $data }) }) }
    }
    if ($ResourceId -eq "$($fixture.Pool)/volumes") {
        return @{ value = @(
            @{ id = "$($fixture.Pool)/volumes/active"; name = 'active'; properties = @{ usageThreshold = 1TB; throughputMibps = 22; provisioningState = 'Succeeded' } }
            @{ id = "$($fixture.Pool)/volumes/idle"; name = 'idle'; properties = @{ usageThreshold = 3TB; throughputMibps = 234; provisioningState = 'Succeeded' } }
        ) }
    }
    if ($ResourceId -eq $fixture.Pool) {
        return @{ id = $ResourceId; name = 'pool'; properties = @{ size = 4TB; serviceLevel = 'Premium'; qosType = 'Manual'; provisioningState = 'Succeeded' } }
    }
    return @{ id = $ResourceId }
}
'@
$transportDefinition = $ast.EndBlock.Statements | Where-Object { $_.Name -eq 'Invoke-AnfArmJson' }
$source = Get-Content $runbook -Raw
$mockRunbook = $source.Remove($transportDefinition.Extent.StartOffset, $transportDefinition.Extent.EndOffset - $transportDefinition.Extent.StartOffset).Insert($transportDefinition.Extent.StartOffset, $transport)
$settings = @{
    AUTOMATION_ASSET_ACCOUNTID = ''
    ANF_CapacityPoolResourceId = $fixture.Pool
    ANF_QosMode = 'MimicAuto'
    ANF_TestMode = 'Yes'
    ANF_EnablePoolScaling = 'Yes'
    ANF_PoolGrowthCeilings = '{}'
}
$previousSettings = @{}
try {
    foreach ($entry in $settings.GetEnumerator()) {
        $previousSettings[$entry.Key] = [Environment]::GetEnvironmentVariable($entry.Key)
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
    }
    $preview = & ([scriptblock]::Create($mockRunbook)) 6>&1 | Out-String
    Assert-Equal $fixture.Writes.Count 0 'Test Mode must make no writes.'
    foreach ($alternate in 'SelfLeveling', 'Performance', 'VolumeEquity') {
        if ($preview -notmatch "Shadow mode \(read only\): $alternate") {
            throw "The runbook did not shadow-test $alternate.`n$preview"
        }
    }
    if ($preview -notmatch 'Consider manually choosing Performance' -or $preview -match 'Pool resize planned') {
        throw "Expected a shadow recommendation instead of pool growth.`n$preview"
    }
} finally {
    foreach ($entry in $previousSettings.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
    }
}
Write-Output 'Mocked entry-point preview and shadow checks passed.'
