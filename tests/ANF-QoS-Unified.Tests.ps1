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
