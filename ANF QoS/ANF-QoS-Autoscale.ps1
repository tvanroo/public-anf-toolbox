#!/usr/bin/env pwsh
<# *********************** WARNING: UNSUPPORTED SCRIPT. USE AT YOUR OWN RISK. ************************
This repository is published publicly as a resource for other Azure NetApp Files (ANF) and Azure specialists. However, please be aware of the following:

1. Unofficial Content: Nothing in this repository is official, supported, or fully tested. This content is my own personal work and is not warranted in any way.
2. No Endorsement: While I work for NetApp, none of this content is officially from NetApp nor Microsoft, nor is it endorsed or supported by NetApp or Microsoft.
3. Use at Your Own Risk: Please use good judgment, test anything you'll run, and ensure you fully understand any code or scripts you use from this repository.

By using any content from this repository, you acknowledge that you do so at your own risk and that you are solely responsible for any consequences that may arise.
*********************** WARNING: UNSUPPORTED SCRIPT. USE AT YOUR OWN RISK. ************************

https://github.com/tvanroo/public-anf-toolbox
Author: Toby vanRoojen - toby.vanroojen (at) netapp.com

.SYNOPSIS
Manage ANF Manual QoS using a manually selected allocation mode.
.DESCRIPTION
See README.md for Automation variables, deployment presets, and upgrade instructions.
#>

$runningInAutomation = $false
if ($env:AUTOMATION_ASSET_ACCOUNTID) {
    $runningInAutomation = $true
    Write-Output "Running in Azure Automation Account: $env:AUTOMATION_ASSET_ACCOUNTID"
}

Write-Output "Loading required Azure PowerShell modules..."
$requiredModules = @('Az.Accounts')

foreach ($module in $requiredModules) {
    try {
        Import-Module $module -Force -ErrorAction Stop
        $moduleInfo = Get-Module $module
        Write-Output "Successfully imported module: $module (Version: $($moduleInfo.Version))"
    } catch {
        Write-Error "Failed to import module $module. Please ensure it is installed."
        throw "Required module $module is not available"
    }
}

function Get-AnfSetting {
    param(
        [Parameter(Mandatory=$true)][string]$Name,
        [Parameter()][object]$Default = $null
    )

    $value = $null
    if ($runningInAutomation -and (Get-Command Get-AutomationVariable -ErrorAction SilentlyContinue)) {
        try {
            $value = Get-AutomationVariable -Name $Name -ErrorAction SilentlyContinue
        } catch {
            $value = $null
        }
    }

    if ($null -eq $value -or [string]::IsNullOrWhiteSpace("$value")) {
        $value = [Environment]::GetEnvironmentVariable($Name)
    }

    if ($null -eq $value -or [string]::IsNullOrWhiteSpace("$value")) {
        return $Default
    }

    return $value
}

function Convert-AnfSettingToInt {
    param(
        [Parameter(Mandatory=$true)][string]$Name,
        [Parameter(Mandatory=$true)][object]$Value,
        [Parameter()][int]$Minimum = 0
    )

    try {
        $converted = [int]$Value
    } catch {
        throw "$Name must be an integer. Current value: '$Value'"
    }

    if ($converted -lt $Minimum) {
        throw "$Name must be greater than or equal to $Minimum. Current value: '$Value'"
    }

    return $converted
}

function Convert-AnfSettingToDouble {
    param(
        [Parameter(Mandatory=$true)][string]$Name,
        [Parameter(Mandatory=$true)][object]$Value,
        [Parameter()][double]$Minimum = 0
    )

    try {
        $converted = [double]$Value
    } catch {
        throw "$Name must be numeric. Current value: '$Value'"
    }

    if ($converted -lt $Minimum) {
        throw "$Name must be greater than or equal to $Minimum. Current value: '$Value'"
    }

    return $converted
}

function Test-AnfYes {
    param([object]$Value)
    return "$Value".Trim().Equals("Yes", [System.StringComparison]::OrdinalIgnoreCase)
}

function Resolve-AnfCapacityPoolResourceId {
    param([Parameter(Mandatory=$true)][string]$CapacityPoolResourceId)

    $normalizedResourceId = "$CapacityPoolResourceId".Trim().TrimEnd("/")
    $pattern = '^/subscriptions/([^/]+)/resourceGroups/([^/]+)/providers/Microsoft\.NetApp/netAppAccounts/([^/]+)/capacityPools/([^/]+)$'
    if ($normalizedResourceId -notmatch $pattern) {
        throw "ANF_CapacityPoolResourceId must be a capacity pool Resource ID in this format: /subscriptions/<subscription-id>/resourceGroups/<resource-group>/providers/Microsoft.NetApp/netAppAccounts/<account>/capacityPools/<pool>"
    }

    return [PSCustomObject]@{
        CapacityPoolResourceId = $normalizedResourceId
        SubscriptionId = $Matches[1]
        ResourceGroupName = $Matches[2]
        AccountName = $Matches[3]
        PoolName = $Matches[4]
    }
}

function Resolve-AnfCapacityPoolResourceIds {
    param([Parameter(Mandatory=$true)][string]$CapacityPoolResourceIds)

    $tokens = @("$CapacityPoolResourceIds" -split '[\r\n;,]+' | ForEach-Object { "$_".Trim() } | Where-Object { $_ })
    if ($tokens.Count -eq 0) {
        throw "ANF_CapacityPoolResourceId must contain at least one capacity pool Resource ID."
    }

    $targets = @()
    $seenResourceIds = @{}
    foreach ($token in $tokens) {
        $target = Resolve-AnfCapacityPoolResourceId -CapacityPoolResourceId $token
        $dedupeKey = $target.CapacityPoolResourceId.ToLowerInvariant()
        if ($seenResourceIds.ContainsKey($dedupeKey)) {
            Write-Warning "Duplicate capacity pool Resource ID ignored: $($target.CapacityPoolResourceId)"
            continue
        }

        $seenResourceIds[$dedupeKey] = $true
        $targets += $target
    }

    return @($targets)
}

function Get-AnfObjectProperty {
    param(
        [Parameter(Mandatory=$true)][object]$InputObject,
        [Parameter(Mandatory=$true)][string[]]$PropertyNames
    )

    foreach ($propertyName in $PropertyNames) {
        if ($InputObject -is [System.Collections.IDictionary] -and $InputObject.Contains($propertyName)) {
            return $InputObject[$propertyName]
        }

        $property = $InputObject.PSObject.Properties | Where-Object { $_.Name -eq $propertyName } | Select-Object -First 1
        if ($property) {
            return $property.Value
        }
    }

    return $null
}

function Resolve-AnfThroughputMibpsFromProperties {
    param([object]$Properties)

    if ($null -eq $Properties) {
        return $null
    }

    $throughputCandidates = @(
        (Get-AnfObjectProperty -InputObject $Properties -PropertyNames @('totalThroughputMibps', 'TotalThroughputMibps')),
        (Get-AnfObjectProperty -InputObject $Properties -PropertyNames @('throughputMibps', 'ThroughputMibps')),
        (Get-AnfObjectProperty -InputObject $Properties -PropertyNames @('provisionedThroughputMibps', 'ProvisionedThroughputMibps')),
        (Get-AnfObjectProperty -InputObject $Properties -PropertyNames @('actualThroughputMibps', 'ActualThroughputMibps')),
        (Get-AnfObjectProperty -InputObject $Properties -PropertyNames @('customThroughputMibps', 'CustomThroughputMibps'))
    )

    foreach ($candidate in $throughputCandidates) {
        if ($null -ne $candidate -and "$candidate" -ne "") {
            try {
                return [double]$candidate
            } catch {}
        }
    }

    return $null
}

function Convert-ToWholeThroughputMibps {
    param(
        [Parameter(Mandatory=$true)][double]$Value,
        [Parameter()][int]$Minimum = 0
    )

    $rounded = [int][math]::Round($Value, 0, [System.MidpointRounding]::AwayFromZero)
    if ($rounded -lt $Minimum) {
        return $Minimum
    }

    return $rounded
}

function Test-AnfFlexibleServiceLevel {
    param([object]$ServiceLevel)

    if ($null -eq $ServiceLevel) {
        return $false
    }

    return "$ServiceLevel".Trim().ToLowerInvariant() -eq "flexible"
}

function Get-AnfClassicManualThroughputPerTiB {
    param([Parameter(Mandatory=$true)][object]$ServiceLevel)

    switch ("$ServiceLevel".Trim()) {
        "Standard" { return 16 }
        "Premium" { return 64 }
        "Ultra" { return 128 }
        default {
            throw "Unsupported service level '$ServiceLevel'. Expected Standard, Premium, Ultra, or Flexible."
        }
    }
}

function Test-AnfTagMatch {
    param(
        [Parameter()][object]$Tags,
        [Parameter(Mandatory=$true)][string]$TagKey,
        [Parameter(Mandatory=$true)][string]$TagValue
    )

    if (-not $Tags) {
        return $false
    }

    if ($Tags -is [System.Collections.IDictionary]) {
        if ($Tags.Contains($TagKey)) {
            return "$($Tags[$TagKey])".Equals($TagValue, [System.StringComparison]::OrdinalIgnoreCase)
        }
        return $false
    }

    $tagProperty = $Tags.PSObject.Properties | Where-Object { $_.Name -eq $TagKey } | Select-Object -First 1
    if ($tagProperty) {
        return "$($tagProperty.Value)".Equals($TagValue, [System.StringComparison]::OrdinalIgnoreCase)
    }

    return $false
}

$tenantId = Get-AnfSetting -Name "ANF_TenantId" -Default "xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx"
$azureEnvironment = [string](Get-AnfSetting -Name 'ANF_AzureEnvironment')
$capacityPoolResourceIdSetting = Get-AnfSetting -Name "ANF_CapacityPoolResourceId"
$anfTargets = @()
if ($capacityPoolResourceIdSetting) {
    $anfTargets = @(Resolve-AnfCapacityPoolResourceIds -CapacityPoolResourceIds $capacityPoolResourceIdSetting)
}

if ($anfTargets.Count -eq 0) {
    Write-Error "ANF_CapacityPoolResourceId must be set before running this script"
    throw "Missing required variable: ANF_CapacityPoolResourceId"
}

$mode = ([string](Get-AnfSetting -Name 'ANF_QosMode')).Trim()
$modes = @('SelfLeveling', 'Performance', 'MimicAuto', 'VolumeEquity')
if ($mode -notin $modes) {
    throw "ANF_QosMode must be one of: $($modes -join ', ')."
}
$mode = [string]($modes -eq $mode)
$testMode = "$((Get-AnfSetting -Name "ANF_TestMode" -Default "Yes"))"
$convertToManualMode = "$((Get-AnfSetting -Name "ANF_ConvertToManualMode" -Default "Yes"))"
$minimumThroughputPerVolume = Convert-AnfSettingToInt -Name "ANF_MinimumThroughputPerVolume" -Value (Get-AnfSetting -Name "ANF_MinimumThroughputPerVolume" -Default 1) -Minimum 1
$throughputLookBackHours = Convert-AnfSettingToInt -Name "ANF_ThroughputLookBackHours" -Value (Get-AnfSetting -Name "ANF_ThroughputLookBackHours" -Default 0) -Minimum 0
if ($throughputLookBackHours -eq 0) {
    $throughputLookBackHours = if ($mode -eq 'Performance') { 168 } else { 24 }
}
$decreaseRequiredCleanDays = Convert-AnfSettingToInt -Name "ANF_DecreaseRequiredCleanDays" -Value (Get-AnfSetting -Name "ANF_DecreaseRequiredCleanDays" -Default 3) -Minimum 1
$levelingAgressionPercent = Convert-AnfSettingToInt -Name "ANF_LevelingAgressionPercent" -Value (Get-AnfSetting -Name "ANF_LevelingAgressionPercent" -Default 10) -Minimum 1
$throughputLimitMetricAllowance = Convert-AnfSettingToDouble -Name "ANF_ThroughputLimitMetricAllowance" -Value (Get-AnfSetting -Name "ANF_ThroughputLimitMetricAllowance" -Default 0) -Minimum 0
$excludeTagKey = "$((Get-AnfSetting -Name "ANF_ExcludeTagKey" -Default $(if ($mode -eq "SelfLeveling") { "ExcludeFromAnfQosSelfLeveling" } else { "ExcludeFromAnfQos$mode" })))"
if ([string]::IsNullOrWhiteSpace($excludeTagKey)) {
    $excludeTagKey = "ExcludeFromAnfQos$mode"
}
$excludeTagValue = "$((Get-AnfSetting -Name "ANF_ExcludeTagValue" -Default "true"))"
$selfLevelingLookBackHours = if ($mode -eq 'SelfLeveling') { $throughputLookBackHours } else { 24 }
$performanceLookBackHours = if ($mode -eq 'Performance') { $throughputLookBackHours } else { 168 }

if (-not (Test-AnfYes -Value $testMode) -and -not "$testMode".Trim().Equals("No", [System.StringComparison]::OrdinalIgnoreCase)) {
    Write-Error "Test Mode is not set to Yes or No. Exiting Script."
    throw "Invalid test mode configuration"
}
if (-not (Test-AnfYes -Value $convertToManualMode) -and -not "$convertToManualMode".Trim().Equals("No", [System.StringComparison]::OrdinalIgnoreCase)) {
    Write-Error "Convert to Manual Mode is not set to Yes or No. Exiting Script."
    throw "Invalid conversion mode configuration"
}

Write-Output "ANF QoS mode: $mode"

$scalePools = [string](Get-AnfSetting -Name 'ANF_EnablePoolScaling' -Default 'No')
if ($scalePools -notin @('Yes', 'No')) {
    throw 'ANF_EnablePoolScaling must be Yes or No.'
}
$poolCeilings = ConvertFrom-Json -AsHashtable -InputObject ([string](Get-AnfSetting -Name 'ANF_PoolGrowthCeilings' -Default '{}')) -ErrorAction Stop
$growthHours = Convert-AnfSettingToInt -Name 'ANF_PoolGrowthLookBackHours' -Value (Get-AnfSetting -Name 'ANF_PoolGrowthLookBackHours' -Default 24) -Minimum 1
$shrinkDays = Convert-AnfSettingToInt -Name 'ANF_PoolShrinkCleanDays' -Value (Get-AnfSetting -Name 'ANF_PoolShrinkCleanDays' -Default 3) -Minimum 1
$limitPercent = Convert-AnfSettingToDouble -Name 'ANF_PoolGrowthLimitHitPercent' -Value (Get-AnfSetting -Name 'ANF_PoolGrowthLimitHitPercent' -Default 5) -Minimum 0
$busyPercent = Convert-AnfSettingToDouble -Name 'ANF_PoolGrowthUtilizationPercent' -Value (Get-AnfSetting -Name 'ANF_PoolGrowthUtilizationPercent' -Default 85) -Minimum 1
$shrinkPercent = Convert-AnfSettingToDouble -Name 'ANF_PoolShrinkUtilizationPercent' -Value (Get-AnfSetting -Name 'ANF_PoolShrinkUtilizationPercent' -Default 50) -Minimum 1
$postShrinkPercent = Convert-AnfSettingToDouble -Name 'ANF_PostShrinkVolumeUtilizationPercent' -Value (Get-AnfSetting -Name 'ANF_PostShrinkVolumeUtilizationPercent' -Default 75) -Minimum 1
if ($limitPercent -ge 100 -or $busyPercent -gt 100 -or $shrinkPercent -ge $postShrinkPercent -or $postShrinkPercent -ge $busyPercent) {
    throw 'Require a limit-hit threshold below 100%, and shrink threshold < post-shrink ceiling < growth utilization threshold <= 100%.'
}
if ($poolCeilings -isnot [System.Collections.IDictionary]) {
    throw 'ANF_PoolGrowthCeilings must be a JSON object keyed by pool resource ID.'
}
$minimumFslPoolThroughputMibps = 128

$anfApiVersion = "2026-04-01"
$bytesPerGiB = [math]::Pow(1024, 3)
$bytesPerTiB = [math]::Pow(1024, 4)
$poolUpdateWaitMaxSeconds = 1800
$poolUpdateWaitSleepSeconds = 20

function Invoke-AnfArmJson {
    param(
        [Parameter(Mandatory=$true)][string]$Method,
        [Parameter(Mandatory=$true)][string]$ResourceId,
        [Parameter(Mandatory=$true)][string]$ApiVersion,
        [Parameter()][string]$QueryString = "",
        [Parameter()][string]$BodyJson
    )

    $context = Get-AzContext -ErrorAction Stop
    $resourceManagerUrl = $context.Environment.ResourceManagerUrl.TrimEnd('/')
    $token = [Microsoft.Azure.Commands.Common.Authentication.AzureSession]::Instance.AuthenticationFactory.Authenticate(
        $context.Account,
        $context.Environment,
        $context.Tenant.Id,
        $null,
        "Never",
        $null,
        "$resourceManagerUrl/"
    ).AccessToken

    $normalizedQueryString = ""
    if ($QueryString) {
        $normalizedQueryString = "$QueryString"
        if ($normalizedQueryString.StartsWith("?")) {
            $normalizedQueryString = "&$($normalizedQueryString.Substring(1))"
        } elseif (-not $normalizedQueryString.StartsWith("&")) {
            $normalizedQueryString = "&$normalizedQueryString"
        }
    }

    $uri = "$resourceManagerUrl$ResourceId" + "?api-version=$ApiVersion$normalizedQueryString"
    $headers = @{
        'Authorization' = "Bearer $token"
        'Content-Type' = 'application/json'
    }

    if ($BodyJson) {
        return Invoke-RestMethod -Uri $uri -Method $Method -Headers $headers -Body $BodyJson -ErrorAction Stop
    }

    return Invoke-RestMethod -Uri $uri -Method $Method -Headers $headers -ErrorAction Stop
}

function New-AnfResourceId {
    param(
        [Parameter(Mandatory=$true)][string]$SubscriptionId,
        [Parameter(Mandatory=$true)][string]$ResourceGroupName,
        [Parameter(Mandatory=$true)][string]$AccountName,
        [Parameter()][string]$PoolName,
        [Parameter()][string]$VolumeName
    )

    $resourceId = "/subscriptions/$SubscriptionId/resourceGroups/$ResourceGroupName/providers/Microsoft.NetApp/netAppAccounts/$AccountName"
    if ($PoolName) {
        $resourceId = "$resourceId/capacityPools/$PoolName"
    }
    if ($VolumeName) {
        $resourceId = "$resourceId/volumes/$VolumeName"
    }

    return $resourceId
}

function Get-AnfMetricSamples {
    param(
        [Parameter(Mandatory=$true)][string]$ResourceId,
        [Parameter(Mandatory=$true)][string]$MetricName,
        [Parameter(Mandatory=$true)][double]$LookBackHours,
        [Parameter()][datetime]$StartTimeUtc,
        [Parameter()][datetime]$EndTimeUtc,
        [Parameter()][string]$Interval = "PT5M"
    )

    if (-not $EndTimeUtc) {
        $EndTimeUtc = (Get-Date).ToUniversalTime()
    }
    if (-not $StartTimeUtc) {
        $StartTimeUtc = $EndTimeUtc.AddHours(-$LookBackHours)
    }

    $timespan = "{0:o}/{1:o}" -f $StartTimeUtc, $EndTimeUtc
    $queryString = "&metricnames=$([uri]::EscapeDataString($MetricName))&timespan=$([uri]::EscapeDataString($timespan))&interval=$Interval&aggregation=Average"
    $metricsResourceId = "$ResourceId/providers/microsoft.insights/metrics"
    $metricsResponse = Invoke-AnfArmJson -Method "GET" -ResourceId $metricsResourceId -ApiVersion "2018-01-01" -QueryString $queryString

    foreach ($metric in @($metricsResponse.value)) {
        foreach ($timeSeries in @($metric.timeseries)) {
            foreach ($dataPoint in @($timeSeries.data)) {
                if ($dataPoint.timeStamp -and $null -ne $dataPoint.average) {
                    [pscustomobject]@{
                        Timestamp = ([datetimeoffset]$dataPoint.timeStamp).UtcDateTime
                        Average = [double]$dataPoint.average
                    }
                }
            }
        }
    }
}

function Get-AnfMetricAverageValues {
    param(
        [string]$ResourceId,
        [string]$MetricName,
        [double]$LookBackHours,
        [datetime]$StartTimeUtc,
        [datetime]$EndTimeUtc,
        [string]$Interval = 'PT5M'
    )

    (Get-AnfMetricSamples @PSBoundParameters).Average
}

function Get-AnfVolumeShortName {
    param([Parameter(Mandatory=$true)][object]$VolumeObject)

    $name = Get-AnfObjectProperty -InputObject $VolumeObject -PropertyNames @('ShortName', 'Name', 'name')
    if ($name -and "$name".Contains('/')) {
        return ("$name".Split('/')[-1])
    }

    if ($name) {
        return "$name"
    }

    $id = Get-AnfObjectProperty -InputObject $VolumeObject -PropertyNames @('Id', 'id')
    if ($id -and "$id" -match "/volumes/([^/]+)$") {
        return $Matches[1]
    }

    throw "Unable to resolve volume short name from volume object."
}

function Convert-AnfRestPool {
    param([Parameter(Mandatory=$true)][object]$Pool)

    $poolProperties = $Pool.properties
    $resolvedSize = Get-AnfObjectProperty -InputObject $poolProperties -PropertyNames @('size', 'Size')
    $resolvedServiceLevel = Get-AnfObjectProperty -InputObject $poolProperties -PropertyNames @('serviceLevel', 'ServiceLevel')
    $resolvedQosType = Get-AnfObjectProperty -InputObject $poolProperties -PropertyNames @('qosType', 'QosType')
    $resolvedProvisioningState = Get-AnfObjectProperty -InputObject $poolProperties -PropertyNames @('provisioningState', 'ProvisioningState')
    $resolvedThroughputMibps = Resolve-AnfThroughputMibpsFromProperties -Properties $poolProperties
    if ($null -eq $resolvedThroughputMibps) {
        $resolvedThroughputMibps = 0
    }

    return [PSCustomObject]@{
        Id = $Pool.id
        Name = $Pool.name
        Size = [double]$resolvedSize
        ServiceLevel = $resolvedServiceLevel
        QosType = $resolvedQosType
        ProvisioningState = $resolvedProvisioningState
        TotalThroughputMibps = [double]$resolvedThroughputMibps
        Raw = $Pool
    }
}

function Convert-AnfRestVolume {
    param([Parameter(Mandatory=$true)][object]$Volume)

    $volumeProperties = $Volume.properties
    $usageThreshold = Get-AnfObjectProperty -InputObject $volumeProperties -PropertyNames @('usageThreshold', 'UsageThreshold')
    $throughputMibps = Resolve-AnfThroughputMibpsFromProperties -Properties $volumeProperties
    if ($null -eq $throughputMibps) {
        $throughputMibps = 0
    }

    return [PSCustomObject]@{
        Id = $Volume.id
        Name = Get-AnfVolumeShortName -VolumeObject $Volume
        UsageThreshold = [double]$usageThreshold
        ThroughputMibps = [double]$throughputMibps
        Tags = $Volume.tags
        Raw = $Volume
    }
}

function Get-AnfAccount {
    param(
        [Parameter(Mandatory=$true)][string]$SubscriptionId,
        [Parameter(Mandatory=$true)][string]$ResourceGroupName,
        [Parameter(Mandatory=$true)][string]$AccountName
    )

    $resourceId = New-AnfResourceId -SubscriptionId $SubscriptionId -ResourceGroupName $ResourceGroupName -AccountName $AccountName
    $account = Invoke-AnfArmJson -Method "GET" -ResourceId $resourceId -ApiVersion $anfApiVersion
    if (-not $account -or -not $account.id) {
        throw "Unable to parse ANF account REST response for $ResourceGroupName/$AccountName."
    }

    return $account
}

function Get-AnfPool {
    param(
        [Parameter(Mandatory=$true)][string]$SubscriptionId,
        [Parameter(Mandatory=$true)][string]$ResourceGroupName,
        [Parameter(Mandatory=$true)][string]$AccountName,
        [Parameter(Mandatory=$true)][string]$PoolName
    )

    $resourceId = New-AnfResourceId -SubscriptionId $SubscriptionId -ResourceGroupName $ResourceGroupName -AccountName $AccountName -PoolName $PoolName
    $poolCandidate = Invoke-AnfArmJson -Method "GET" -ResourceId $resourceId -ApiVersion $anfApiVersion
    if (-not $poolCandidate -or -not $poolCandidate.properties) {
        throw "Unable to parse capacity pool REST response for $ResourceGroupName/$AccountName/$PoolName."
    }

    return Convert-AnfRestPool -Pool $poolCandidate
}

function Get-AnfVolumes {
    param(
        [Parameter(Mandatory=$true)][string]$SubscriptionId,
        [Parameter(Mandatory=$true)][string]$ResourceGroupName,
        [Parameter(Mandatory=$true)][string]$AccountName,
        [Parameter(Mandatory=$true)][string]$PoolName
    )

    $resourceId = "$(New-AnfResourceId -SubscriptionId $SubscriptionId -ResourceGroupName $ResourceGroupName -AccountName $AccountName -PoolName $PoolName)/volumes"
    $response = Invoke-AnfArmJson -Method 'GET' -ResourceId $resourceId -ApiVersion $anfApiVersion
    $seenPages = [System.Collections.Generic.HashSet[string]]::new()
    while ($response) {
        foreach ($volume in $response.value) {
            Convert-AnfRestVolume -Volume $volume
        }
        if (-not $response.nextLink) {
            break
        }

        $next = [uri]$response.nextLink
        $management = [uri](Get-AzContext -ErrorAction Stop).Environment.ResourceManagerUrl
        if ($next.Scheme -ne $management.Scheme -or $next.Authority -ne $management.Authority -or
            $next.AbsolutePath -ne $resourceId -or -not $seenPages.Add($next.AbsoluteUri)) {
            throw "Unexpected volume pagination link for '$resourceId'."
        }
        $query = $next.Query.TrimStart('?') -split '&' | Where-Object { $_ -notmatch '^api-version=' }
        $response = Invoke-AnfArmJson -Method 'GET' -ResourceId $resourceId -ApiVersion $anfApiVersion -QueryString ($query -join '&')
    }
}

function Update-AnfPoolQosTypeManual {
    param([Parameter(Mandatory=$true)][string]$PoolResourceId)

    $body = @{
        properties = @{
            qosType = "Manual"
        }
    } | ConvertTo-Json -Depth 3

    $null = Invoke-AnfArmJson -Method "PATCH" -ResourceId $PoolResourceId -ApiVersion $anfApiVersion -BodyJson $body
}

function Update-AnfPoolSize {
    param(
        [Parameter(Mandatory=$true)][string]$PoolResourceId,
        [Parameter(Mandatory=$true)][double]$TargetSizeBytes
    )

    $body = @{
        properties = @{
            size = $TargetSizeBytes
        }
    } | ConvertTo-Json -Depth 3

    $null = Invoke-AnfArmJson -Method "PATCH" -ResourceId $PoolResourceId -ApiVersion $anfApiVersion -BodyJson $body
}

function Update-AnfVolumeThroughput {
    param(
        [Parameter(Mandatory=$true)][string]$VolumeResourceId,
        [Parameter(Mandatory=$true)][int]$TargetThroughputMibps
    )

    $body = @{
        properties = @{
            throughputMibps = $TargetThroughputMibps
        }
    } | ConvertTo-Json -Depth 3

    $null = Invoke-AnfArmJson -Method "PATCH" -ResourceId $VolumeResourceId -ApiVersion $anfApiVersion -BodyJson $body
}

function Wait-AnfVolumeThroughput {
    param([string]$VolumeResourceId, [int]$TargetThroughputMibps)

    $deadline = [datetime]::UtcNow.AddSeconds($poolUpdateWaitMaxSeconds)
    do {
        $volume = Invoke-AnfArmJson -Method 'GET' -ResourceId $VolumeResourceId -ApiVersion $anfApiVersion
        $state = $volume.properties.provisioningState
        $actual = Resolve-AnfThroughputMibpsFromProperties -Properties $volume.properties
        if ($state -eq 'Succeeded' -and $actual -eq $TargetThroughputMibps) {
            return
        }
        if ($state -in @('Failed', 'Canceled') -or [datetime]::UtcNow -ge $deadline) {
            throw "Azure did not confirm $TargetThroughputMibps MiB/s for '$VolumeResourceId'. State: $state. Actual: $actual."
        }
        Start-Sleep -Seconds $poolUpdateWaitSleepSeconds
    } while ($true)
}

function Update-AnfFslPoolThroughput {
    param(
        [Parameter(Mandatory=$true)][string]$PoolResourceId,
        [Parameter(Mandatory=$true)][int]$TargetThroughputMibps
    )

    $body = @{ properties = @{ customThroughputMibps = $TargetThroughputMibps } } | ConvertTo-Json -Depth 3
    $null = Invoke-AnfArmJson -Method 'PATCH' -ResourceId $PoolResourceId -ApiVersion $anfApiVersion -BodyJson $body
}

function Get-AnfPoolThroughputBudgetMibps {
    param([Parameter(Mandatory=$true)][object]$Pool)

    if (Test-AnfFlexibleServiceLevel -ServiceLevel $Pool.ServiceLevel) {
        if ($Pool.QosType -ne "Manual") {
            throw "Flexible Service Level pools require Manual QoS. Pool '$($Pool.Name)' has QoS type '$($Pool.QosType)'."
        }

        if ($Pool.TotalThroughputMibps -le 0) {
            throw "Unable to determine current FSL pool throughput for '$($Pool.Name)'."
        }

        return (Convert-ToWholeThroughputMibps -Value $Pool.TotalThroughputMibps -Minimum $minimumFslPoolThroughputMibps)
    }

    $throughputPerTiB = Get-AnfClassicManualThroughputPerTiB -ServiceLevel $Pool.ServiceLevel
    $poolTiB = [double]$Pool.Size / $bytesPerTiB
    return (Convert-ToWholeThroughputMibps -Value ($poolTiB * $throughputPerTiB) -Minimum 1)
}

function Wait-AnfPoolThroughputBudget {
    param(
        [Parameter(Mandatory=$true)][string]$SubscriptionId,
        [Parameter(Mandatory=$true)][string]$ResourceGroupName,
        [Parameter(Mandatory=$true)][string]$AccountName,
        [Parameter(Mandatory=$true)][string]$PoolName,
        [Parameter(Mandatory=$true)][int]$TargetPoolThroughputMibps
    )

    $deadline = (Get-Date).AddSeconds($poolUpdateWaitMaxSeconds)
    do {
        $pool = Get-AnfPool -SubscriptionId $SubscriptionId -ResourceGroupName $ResourceGroupName -AccountName $AccountName -PoolName $PoolName
        $budget = Get-AnfPoolThroughputBudgetMibps -Pool $pool
        $provisioningState = "$($pool.ProvisioningState)"
        $poolReady = [string]::IsNullOrWhiteSpace($provisioningState) -or $provisioningState.Equals("Succeeded", [System.StringComparison]::OrdinalIgnoreCase)
        if ($budget -eq $TargetPoolThroughputMibps -and $poolReady) {
            Write-Verbose "Confirmed pool throughput budget is $budget MiB/s."
            return $pool
        }

        if ((Get-Date) -gt $deadline) {
            throw "Timed out waiting for pool throughput budget to reach $TargetPoolThroughputMibps MiB/s and provisioning to complete. Current budget: $budget MiB/s. Current provisioning state: $provisioningState."
        }

        Write-Verbose "Waiting for pool throughput budget to reach $TargetPoolThroughputMibps MiB/s and provisioning to complete. Current budget: $budget MiB/s. Current provisioning state: $provisioningState."
        Start-Sleep -Seconds $poolUpdateWaitSleepSeconds
    } while ($true)
}

function Test-AnfMetricCleanForWindows {
    param(
        [Parameter(Mandatory=$true)][string]$VolumeResourceId,
        [Parameter(Mandatory=$true)][int]$CleanWindowDays,
        [Parameter(Mandatory=$true)][double]$Allowance
    )

    $windowAnchorEnd = (Get-Date).ToUniversalTime()
    for ($dayOffset = $CleanWindowDays; $dayOffset -ge 1; $dayOffset--) {
        $windowStart = $windowAnchorEnd.AddHours(-24 * $dayOffset)
        $windowEnd = $windowAnchorEnd.AddHours(-24 * ($dayOffset - 1))
        $windowValues = @(Get-AnfMetricAverageValues -ResourceId $VolumeResourceId -MetricName 'throughputLimitReached' -LookBackHours 24 -StartTimeUtc $windowStart -EndTimeUtc $windowEnd -Interval "PT1H")
        if ($windowValues.Count -eq 0) {
            return $false
        }

        $windowMax = [double](($windowValues | Measure-Object -Maximum).Maximum)
        if ($windowMax -gt $Allowance) {
            return $false
        }
    }

    return $true
}

function Get-AnfSelfLevelingPlan {
    param(
        [Parameter(Mandatory=$true)][object[]]$Volumes,
        [Parameter(Mandatory=$true)][int]$ManagedThroughputBudgetMibps,
        [Parameter(Mandatory=$true)][int]$MinimumThroughputPerVolume,
        [Parameter(Mandatory=$true)][int]$LevelingAgressionPercent,
        [Parameter(Mandatory=$true)][double]$ThroughputLimitMetricAllowance
    )

    if ($Volumes.Count -eq 0) {
        return @()
    }

    $minimumTotal = $Volumes.Count * $MinimumThroughputPerVolume
    if ($minimumTotal -gt $ManagedThroughputBudgetMibps) {
        throw "Minimum throughput requirement exceeds available managed pool throughput. Volumes=$($Volumes.Count), MinimumPerVolume=$MinimumThroughputPerVolume MiB/s, Required=$minimumTotal MiB/s, Available=$ManagedThroughputBudgetMibps MiB/s."
    }

    $totalCurrentThroughput = [double](($Volumes | Measure-Object -Property CurrentThroughputMibps -Sum).Sum)
    $unallocatedThroughput = [math]::Max(0, $ManagedThroughputBudgetMibps - $totalCurrentThroughput)
    $volumeRows = foreach ($volume in $Volumes) {
        [PSCustomObject]@{
            ShortName = $volume.ShortName
            VolumeId = $volume.VolumeId
            ThroughputLimitMetric = [double]$volume.ThroughputLimitMetric
            CurrentThroughputMibps = [double]$volume.CurrentThroughputMibps
            CleanLastNFullDays = [bool]$volume.CleanLastNFullDays
            Performant = if ([double]$volume.ThroughputLimitMetric -le $ThroughputLimitMetricAllowance) { "Yes" } else { "No" }
            ThroughputToGiveUpMibps = 0.0
            MetricWeightPercentage = 0.0
            NewThroughputMibps = 0
            UnusedThroughputShareMibps = 0
            NetChangeInThroughputMibps = 0
        }
    }

    $nonPerformantCount = @($volumeRows | Where-Object { $_.Performant -eq "No" }).Count
    $allVolumesNonPerformant = $nonPerformantCount -eq $volumeRows.Count

    foreach ($row in $volumeRows) {
        if (($row.Performant -eq "Yes" -or $allVolumesNonPerformant) -and $row.CurrentThroughputMibps -gt $MinimumThroughputPerVolume) {
            $row.ThroughputToGiveUpMibps = [math]::Round([math]::Min(
                ($row.CurrentThroughputMibps * $LevelingAgressionPercent / 100),
                ($row.CurrentThroughputMibps - $MinimumThroughputPerVolume)
            ), 3)
        }
    }

    $totalMetric = [double](($volumeRows | Measure-Object -Property ThroughputLimitMetric -Sum).Sum)
    $totalAvailableThroughputToGiveUp = [double](($volumeRows | Measure-Object -Property ThroughputToGiveUpMibps -Sum).Sum) + $unallocatedThroughput
    if ($totalMetric -gt 0) {
        foreach ($row in $volumeRows) {
            $row.MetricWeightPercentage = [math]::Round(($row.ThroughputLimitMetric / $totalMetric) * 100, 3)
            $rawTarget = ($row.CurrentThroughputMibps - $row.ThroughputToGiveUpMibps) + ($totalAvailableThroughputToGiveUp * $row.MetricWeightPercentage / 100)
            $row.NewThroughputMibps = Convert-ToWholeThroughputMibps -Value $rawTarget -Minimum $MinimumThroughputPerVolume
        }
    } else {
        foreach ($row in $volumeRows) {
            if ($row.CleanLastNFullDays -and $row.CurrentThroughputMibps -gt $MinimumThroughputPerVolume) {
                $rawTarget = $row.CurrentThroughputMibps - $row.ThroughputToGiveUpMibps
                $row.NewThroughputMibps = Convert-ToWholeThroughputMibps -Value $rawTarget -Minimum $MinimumThroughputPerVolume
            } else {
                $row.NewThroughputMibps = Convert-ToWholeThroughputMibps -Value $row.CurrentThroughputMibps -Minimum $MinimumThroughputPerVolume
            }
        }
    }

    foreach ($row in $volumeRows) {
        if ($row.NewThroughputMibps -lt $row.CurrentThroughputMibps -and -not $row.CleanLastNFullDays) {
            $row.NewThroughputMibps = Convert-ToWholeThroughputMibps -Value $row.CurrentThroughputMibps -Minimum $MinimumThroughputPerVolume
        }
    }

    $plannedTargetTotal = [int](($volumeRows | Measure-Object -Property NewThroughputMibps -Sum).Sum)
    $targetManagedThroughputBudget = [int][math]::Max($ManagedThroughputBudgetMibps, $plannedTargetTotal)
    $remainingThroughput = [int]($targetManagedThroughputBudget - $plannedTargetTotal)
    if ($remainingThroughput -gt 0) {
        $totalTargetThroughput = [double](($volumeRows | Measure-Object -Property NewThroughputMibps -Sum).Sum)
        $totalCurrentThroughputForWeights = [double](($volumeRows | Measure-Object -Property CurrentThroughputMibps -Sum).Sum)
        $weightedRows = foreach ($row in $volumeRows) {
            $weight = if ($totalMetric -gt 0) {
                [double]$row.ThroughputLimitMetric
            } elseif ($totalTargetThroughput -gt 0) {
                [double]$row.NewThroughputMibps
            } elseif ($totalCurrentThroughputForWeights -gt 0) {
                [double]$row.CurrentThroughputMibps
            } else {
                1.0
            }

            [PSCustomObject]@{
                ShortName = $row.ShortName
                Row = $row
                Weight = $weight
                FractionalRemainder = 0.0
            }
        }

        $totalWeight = [double](($weightedRows | Measure-Object -Property Weight -Sum).Sum)
        if ($totalWeight -le 0) {
            foreach ($weightedRow in $weightedRows) {
                $weightedRow.Weight = 1.0
            }
            $totalWeight = [double]$weightedRows.Count
        }

        $extraAllocatedThroughput = 0
        foreach ($weightedRow in $weightedRows) {
            $rawExtra = ([double]$remainingThroughput * [double]$weightedRow.Weight) / $totalWeight
            $extraThroughput = [int][math]::Floor($rawExtra)
            $weightedRow.FractionalRemainder = [double]($rawExtra - $extraThroughput)
            if ($extraThroughput -gt 0) {
                $weightedRow.Row.NewThroughputMibps += $extraThroughput
                $weightedRow.Row.UnusedThroughputShareMibps += $extraThroughput
                $extraAllocatedThroughput += $extraThroughput
            }
        }

        $roundingRemainder = [int]($remainingThroughput - $extraAllocatedThroughput)
        if ($roundingRemainder -gt 0) {
            foreach ($weightedRow in @($weightedRows | Sort-Object -Property FractionalRemainder, ShortName -Descending | Select-Object -First $roundingRemainder)) {
                $weightedRow.Row.NewThroughputMibps += 1
                $weightedRow.Row.UnusedThroughputShareMibps += 1
            }
        }
    }

    foreach ($row in $volumeRows) {
        $row.NetChangeInThroughputMibps = [int]($row.NewThroughputMibps - (Convert-ToWholeThroughputMibps -Value $row.CurrentThroughputMibps -Minimum 0))
    }

    return @($volumeRows | Sort-Object -Property NetChangeInThroughputMibps, ShortName)
}

function Get-AnfPerformancePlan {
    param(
        [Parameter(Mandatory=$true)][object[]]$Volumes,
        [Parameter(Mandatory=$true)][int]$PoolThroughputBudgetMibps,
        [Parameter(Mandatory=$true)][int]$MinimumThroughputPerVolume
    )

    if ($Volumes.Count -eq 0) {
        return @()
    }

    $minimumTotal = $Volumes.Count * $MinimumThroughputPerVolume
    if ($minimumTotal -gt $PoolThroughputBudgetMibps) {
        throw "Minimum throughput requirement exceeds available pool throughput. Volumes=$($Volumes.Count), MinimumPerVolume=$MinimumThroughputPerVolume MiB/s, Required=$minimumTotal MiB/s, Available=$PoolThroughputBudgetMibps MiB/s."
    }

    $totalThroughputMetric = [double](($Volumes | Measure-Object -Property ThroughputMetric -Sum).Sum)
    $sizeFallbackUsed = $false
    $weightPropertyName = "ThroughputMetric"
    $weightDenominator = $totalThroughputMetric

    if ($weightDenominator -le 0) {
        $sizeFallbackUsed = $true
        $weightPropertyName = "SizeGiB"
        $weightDenominator = [double](($Volumes | Measure-Object -Property SizeGiB -Sum).Sum)
        if ($weightDenominator -le 0) {
            throw "Total throughput metric and total volume size are both 0. Cannot calculate performance allocation."
        }
    }

    $remainingThroughput = $PoolThroughputBudgetMibps - $minimumTotal
    $planRows = foreach ($volume in $Volumes) {
        $weightValue = [double]$volume.$weightPropertyName
        $metricWeightPercentage = if ($weightDenominator -gt 0) { [math]::Round(($weightValue / $weightDenominator) * 100, 3) } else { 0 }
        $rawTarget = $MinimumThroughputPerVolume + (($remainingThroughput * $weightValue) / $weightDenominator)
        $floorTarget = [math]::Floor($rawTarget)
        [PSCustomObject]@{
            ShortName = $volume.ShortName
            VolumeId = $volume.VolumeId
            SizeGiB = $volume.SizeGiB
            ThroughputMetric = [math]::Round([double]$volume.ThroughputMetric, 3)
            MetricWeightPercentage = $metricWeightPercentage
            SizeFallbackUsed = $sizeFallbackUsed
            CurrentThroughputMibps = [int][math]::Round([double]$volume.CurrentThroughputMibps, 0, [System.MidpointRounding]::AwayFromZero)
            NewThroughputMibps = [int]$floorTarget
            FractionalRemainder = [double]($rawTarget - $floorTarget)
            NetChangeInThroughputMibps = 0
        }
    }

    $allocatedThroughput = [int](($planRows | Measure-Object -Property NewThroughputMibps -Sum).Sum)
    $remainingRoundingThroughput = $PoolThroughputBudgetMibps - $allocatedThroughput
    if ($remainingRoundingThroughput -gt 0) {
        $roundingOrder = @(
            $planRows | Sort-Object `
                @{ Expression = 'FractionalRemainder'; Descending = $true },
                @{ Expression = 'ShortName'; Ascending = $true }
        )
        foreach ($row in @($roundingOrder | Select-Object -First $remainingRoundingThroughput)) {
            $row.NewThroughputMibps += 1
        }
    }

    foreach ($row in $planRows) {
        $row.NetChangeInThroughputMibps = $row.NewThroughputMibps - $row.CurrentThroughputMibps
    }

    return @($planRows | Sort-Object -Property NetChangeInThroughputMibps, ShortName)
}

function Get-AnfMimicAutoPlan {
    param(
        [Parameter(Mandatory=$true)][object[]]$Volumes,
        [Parameter(Mandatory=$true)][int]$PoolThroughputBudgetMibps,
        [Parameter(Mandatory=$true)][int]$MinimumThroughputPerVolume
    )

    if ($Volumes.Count -eq 0) {
        return @()
    }

    $minimumTotal = $Volumes.Count * $MinimumThroughputPerVolume
    if ($minimumTotal -gt $PoolThroughputBudgetMibps) {
        throw "Minimum throughput requirement exceeds available pool throughput. Volumes=$($Volumes.Count), MinimumPerVolume=$MinimumThroughputPerVolume MiB/s, Required=$minimumTotal MiB/s, Available=$PoolThroughputBudgetMibps MiB/s."
    }

    $totalSizeGiB = [double](($Volumes | Measure-Object -Property SizeGiB -Sum).Sum)
    if ($totalSizeGiB -le 0) {
        throw "Total volume size is 0 GiB. Cannot calculate mimic-auto allocation."
    }

    $remainingThroughput = $PoolThroughputBudgetMibps - $minimumTotal
    $planRows = foreach ($volume in $Volumes) {
        $rawTarget = $MinimumThroughputPerVolume + (($remainingThroughput * [double]$volume.SizeGiB) / $totalSizeGiB)
        $floorTarget = [math]::Floor($rawTarget)
        [PSCustomObject]@{
            ShortName = $volume.ShortName
            VolumeId = $volume.VolumeId
            SizeGiB = $volume.SizeGiB
            CapacityPercentage = [math]::Round(([double]$volume.SizeGiB / $totalSizeGiB) * 100, 3)
            CurrentThroughputMibps = [int][math]::Round([double]$volume.CurrentThroughputMibps, 0, [System.MidpointRounding]::AwayFromZero)
            NewThroughputMibps = [int]$floorTarget
            FractionalRemainder = [double]($rawTarget - $floorTarget)
            NetChangeInThroughputMibps = 0
        }
    }

    $allocatedThroughput = [int](($planRows | Measure-Object -Property NewThroughputMibps -Sum).Sum)
    $remainingRoundingThroughput = $PoolThroughputBudgetMibps - $allocatedThroughput
    if ($remainingRoundingThroughput -gt 0) {
        foreach ($row in @($planRows | Sort-Object -Property FractionalRemainder, ShortName -Descending | Select-Object -First $remainingRoundingThroughput)) {
            $row.NewThroughputMibps += 1
        }
    }

    foreach ($row in $planRows) {
        $row.NetChangeInThroughputMibps = $row.NewThroughputMibps - $row.CurrentThroughputMibps
    }

    return @($planRows | Sort-Object -Property NetChangeInThroughputMibps, ShortName)
}

function Get-AnfVolumeEquityPlan {
    param(
        [Parameter(Mandatory=$true)][object[]]$Volumes,
        [Parameter(Mandatory=$true)][int]$PoolThroughputBudgetMibps,
        [Parameter(Mandatory=$true)][int]$MinimumThroughputPerVolume
    )

    if ($Volumes.Count -eq 0) {
        return @()
    }

    $minimumTotal = $Volumes.Count * $MinimumThroughputPerVolume
    if ($minimumTotal -gt $PoolThroughputBudgetMibps) {
        throw "Minimum throughput requirement exceeds available pool throughput. Volumes=$($Volumes.Count), MinimumPerVolume=$MinimumThroughputPerVolume MiB/s, Required=$minimumTotal MiB/s, Available=$PoolThroughputBudgetMibps MiB/s."
    }

    $baseTarget = [int][math]::Floor($PoolThroughputBudgetMibps / $Volumes.Count)
    if ($baseTarget -lt $MinimumThroughputPerVolume) {
        throw "Equal-share target is below the configured minimum throughput. Volumes=$($Volumes.Count), Target=$baseTarget MiB/s, MinimumPerVolume=$MinimumThroughputPerVolume MiB/s."
    }

    $remainderThroughput = [int]($PoolThroughputBudgetMibps - ($baseTarget * $Volumes.Count))
    $volumeIndex = 0
    $orderedVolumes = @($Volumes | Sort-Object -Property ShortName)
    $planRows = foreach ($volume in $orderedVolumes) {
        $extraThroughput = if ($volumeIndex -lt $remainderThroughput) { 1 } else { 0 }
        $targetThroughput = $baseTarget + $extraThroughput
        $volumeIndex += 1

        [PSCustomObject]@{
            ShortName = $volume.ShortName
            VolumeId = $volume.VolumeId
            SizeGiB = $volume.SizeGiB
            ThroughputSharePercentage = [math]::Round(($targetThroughput / $PoolThroughputBudgetMibps) * 100, 3)
            CurrentThroughputMibps = [int][math]::Round([double]$volume.CurrentThroughputMibps, 0, [System.MidpointRounding]::AwayFromZero)
            NewThroughputMibps = [int]$targetThroughput
            NetChangeInThroughputMibps = 0
        }
    }

    foreach ($row in $planRows) {
        $row.NetChangeInThroughputMibps = $row.NewThroughputMibps - $row.CurrentThroughputMibps
    }

    return @($planRows | Sort-Object -Property NetChangeInThroughputMibps, ShortName)
}

function Get-AnfModePlan {
    param(
        [Parameter(Mandatory)][ValidateSet('SelfLeveling', 'Performance', 'MimicAuto', 'VolumeEquity')][string]$Mode,
        [Parameter(Mandatory)][object[]]$Volumes,
        [Parameter(Mandatory)][int]$Budget
    )

    if ($Budget -lt $Volumes.Count * $minimumThroughputPerVolume) {
        throw "The managed pool budget of $Budget MiB/s cannot satisfy the configured per-volume minimum."
    }

    $allocation = @{
        Volumes = $Volumes
        MinimumThroughputPerVolume = $minimumThroughputPerVolume
    }
    if ($Mode -eq 'SelfLeveling') {
        return Get-AnfSelfLevelingPlan @allocation -ManagedThroughputBudgetMibps $Budget -LevelingAgressionPercent $levelingAgressionPercent -ThroughputLimitMetricAllowance $throughputLimitMetricAllowance
    }

    $allocation.PoolThroughputBudgetMibps = $Budget
    switch ($Mode) {
        'Performance' { Get-AnfPerformancePlan @allocation }
        'MimicAuto' { Get-AnfMimicAutoPlan @allocation }
        'VolumeEquity' { Get-AnfVolumeEquityPlan @allocation }
    }
}

function Get-AnfPercentile {
    param([double[]]$Values, [double]$Percentile)

    if ($Values.Count -gt 0) {
        $sorted = @($Values | Sort-Object)
        $sorted[[int][math]::Ceiling($Percentile * $sorted.Count / 100) - 1]
    }
}

function Get-AnfPoolTelemetry {
    param([object[]]$Volumes, [int]$Hours, [datetime]$EndTimeUtc)

    $startTimeUtc = $EndTimeUtc.AddHours(-$Hours)
    $window = @{
        LookBackHours = $Hours
        StartTimeUtc = $startTimeUtc
        EndTimeUtc = $EndTimeUtc
    }
    $volumeById = @{}
    $buckets = @{}
    for ($time = $startTimeUtc; $time -lt $EndTimeUtc; $time = $time.AddMinutes(5)) {
        $buckets[$time] = [pscustomobject]@{ Count = 0; Throughput = 0.0 }
    }
    $expected = $buckets.Count

    foreach ($volume in $Volumes) {
        $throughput = @{}
        $limits = @{}
        foreach ($sample in Get-AnfMetricSamples @window -ResourceId $volume.Id -MetricName 'TotalThroughput') {
            if ($buckets.ContainsKey($sample.Timestamp)) {
                $throughput[$sample.Timestamp] = $sample.Average / 1MB
            }
        }
        foreach ($sample in Get-AnfMetricSamples @window -ResourceId $volume.Id -MetricName 'throughputLimitReached') {
            if ($buckets.ContainsKey($sample.Timestamp)) {
                $limits[$sample.Timestamp] = $sample.Average
            }
        }
        foreach ($time in $throughput.Keys) {
            $buckets[$time].Count++
            $buckets[$time].Throughput += $throughput[$time]
        }
        $volumeById[$volume.Id] = [pscustomobject]@{
            Peak = Get-AnfPercentile -Values @($throughput.Values) -Percentile 95
            Limits = $limits
            Complete = $throughput.Count -eq $expected -and $limits.Count -eq $expected
        }
    }
    $poolThroughput = @{}
    foreach ($time in $buckets.Keys) {
        if ($buckets[$time].Count -eq $Volumes.Count) {
            $poolThroughput[$time] = $buckets[$time].Throughput
        }
    }
    [pscustomobject]@{
        Volume = $volumeById
        PoolThroughput = $poolThroughput
        Complete = $poolThroughput.Count -eq $expected -and @($volumeById.Values | Where-Object { -not $_.Complete }).Count -eq 0
    }
}

function Write-AnfShadowPlans {
    param([string]$ActiveMode, [object[]]$Volumes, [int]$Budget, [object]$Telemetry, [string[]]$ConstrainedIds)

    if (-not $Telemetry.Complete) {
        Write-Output 'Shadow recommendation withheld because the telemetry window is incomplete.'
        return
    }

    $recommendations = @(foreach ($alternate in $modes | Where-Object { $_ -ne $ActiveMode }) {
        try {
            $candidate = @(Get-AnfModePlan -Mode $alternate -Volumes $Volumes -Budget $Budget)
            Write-Host "Shadow mode (read only): $alternate"
            $candidate | Format-Table ShortName, CurrentThroughputMibps, NewThroughputMibps |
                Out-String | Write-Host

            if (($candidate | Measure-Object -Property NewThroughputMibps -Sum).Sum -gt $Budget) {
                continue
            }
            $leastGain = [double]::PositiveInfinity
            $safe = $true
            foreach ($row in $candidate) {
                $peak = $Telemetry.Volume[$row.VolumeId].Peak
                $gain = $row.NewThroughputMibps - $row.CurrentThroughputMibps
                if ($row.VolumeId -in $ConstrainedIds) {
                    $leastGain = [math]::Min($leastGain, $gain)
                    if ($gain -lt 1 -or $peak -ge $row.NewThroughputMibps) {
                        $safe = $false
                    }
                } elseif ($gain -lt 0 -and $peak -gt $postShrinkPercent / 100 * $row.NewThroughputMibps) {
                    $safe = $false
                }
            }
            if ($safe) {
                [pscustomobject]@{ Mode = $alternate; SmallestGainMibps = $leastGain }
            }
        } catch {
            Write-Warning "Could not calculate the $alternate shadow plan: $($_.Exception.Message)"
        }
    })
    $best = $recommendations | Sort-Object SmallestGainMibps -Descending | Select-Object -First 1
    if ($best) {
        Write-Output "Consider manually choosing $($best.Mode). At the current pool budget, it increases each constrained volume's allocation by at least $($best.SmallestGainMibps) MiB/s."
    } else {
        Write-Output 'No alternate mode passed the same-budget shadow checks.'
    }
}

function Get-AnfClassicGrowthCeiling {
    param([object]$Pool, [string]$SubscriptionId)

    $published = 2048
    $location = [string]$Pool.Raw.location
    if ($location -match '^[a-z0-9]+$') {
        try {
            $usage = Invoke-AnfArmJson -Method 'GET' -ResourceId "/subscriptions/$SubscriptionId/providers/Microsoft.NetApp/locations/$location/usages" -ApiVersion '2026-05-01'
            $capacity = $usage.value | Where-Object { $_.name.value -eq 'totalTibsPerSubscription' } | Select-Object -First 1
            if ($capacity.properties.limit -gt 0 -and $null -ne $capacity.properties.currentValue) {
                $remaining = [math]::Max(0, $capacity.properties.limit - $capacity.properties.currentValue)
                return [int][math]::Min($published, $Pool.Size / $bytesPerTiB + $remaining)
            }
        } catch {
            Write-Verbose 'Regional quota could not be read with this context. Azure still enforces it on resize.'
        }
    }
    return $published
}

function Get-AnfResizeCandidate {
    param(
        [object]$Pool,
        [object[]]$AllVolumes,
        [object[]]$Inputs,
        [int]$Budget,
        [int]$Reserved,
        [string[]]$GrowFor,
        [object]$ShrinkTelemetry,
        [int]$ClassicCeilingTiB = 2048
    )

    $flexible = Test-AnfFlexibleServiceLevel -ServiceLevel $Pool.ServiceLevel
    $sizeTiB = [int]($Pool.Size / $bytesPerTiB)
    $ceiling = $ClassicCeilingTiB
    $step = 1
    $current = $sizeTiB
    $rate = 1
    $floor = 1
    if ($flexible) {
        $ceiling = $sizeTiB * 640
        $current = $Budget
        $step = [int][math]::Ceiling($current / 10)
        $floor = $minimumFslPoolThroughputMibps
    } else {
        $rate = Get-AnfClassicManualThroughputPerTiB -ServiceLevel $Pool.ServiceLevel
        if (@($AllVolumes | Where-Object { $_.Raw.properties.networkFeatures -ne 'Standard' }).Count -gt 0) {
            $floor = 4
        }
        $totalQuota = ($AllVolumes | Measure-Object -Property UsageThreshold -Sum).Sum
        if (@($AllVolumes | Where-Object UsageThreshold -le 0).Count -gt 0) {
            $floor = $current
        } else {
            $floor = [math]::Max($floor, [math]::Ceiling($totalQuota / $bytesPerTiB))
        }
    }

    if ($GrowFor.Count -gt 0) {
        $configured = 0
        foreach ($entry in $poolCeilings.GetEnumerator()) {
            if ($entry.Key -eq $Pool.Id) {
                $null = [int]::TryParse([string]$entry.Value, [ref]$configured)
                break
            }
        }
        if ($configured -le 0) {
            Write-Warning "Growth held: configure an explicit maximum for '$($Pool.Id)'."
            return
        }
        $target = [math]::Min($current + $step, [math]::Min($configured, $ceiling))
        if ($target -le $current) {
            Write-Warning "Growth held at the configured or Azure maximum for '$($Pool.Id)'."
            return
        }
    } elseif ($ShrinkTelemetry) {
        $target = [math]::Max($floor, $current - $step)
        if ($target -ge $current) {
            return
        }
    } else {
        return
    }

    $targetBudget = [int]($target * $rate)
    if ($targetBudget - $Reserved -lt $Inputs.Count * $minimumThroughputPerVolume) {
        return
    }
    $plan = @(Get-AnfModePlan -Mode $mode -Volumes $Inputs -Budget ($targetBudget - $Reserved))
    if (($plan | Measure-Object -Property NewThroughputMibps -Sum).Sum + $Reserved -gt $targetBudget) {
        Write-Warning "Resize held: planned allocations exceed $targetBudget MiB/s."
        return
    }
    foreach ($row in $plan) {
        if ($row.VolumeId -in $GrowFor -and $row.NewThroughputMibps - $row.CurrentThroughputMibps -lt 1) {
            Write-Warning "Growth held: the proposed step gives '$($row.ShortName)' less than 1 MiB/s of relief."
            return
        }
        if ($ShrinkTelemetry -and $ShrinkTelemetry.Volume[$row.VolumeId].Peak -gt $row.NewThroughputMibps * $postShrinkPercent / 100) {
            Write-Warning "Shrink held: '$($row.ShortName)' needs more headroom than the $targetBudget MiB/s pool can provide."
            return
        }
    }
    if ($ShrinkTelemetry) {
        $poolPeak = Get-AnfPercentile -Values @($ShrinkTelemetry.PoolThroughput.Values) -Percentile 95
        if ($poolPeak -gt $targetBudget * $postShrinkPercent / 100) {
            Write-Warning "Shrink held: concurrent pool demand exceeds projected headroom at $targetBudget MiB/s."
            return
        }
    }

    [pscustomobject]@{
        Budget = $targetBudget
        SizeBytes = if ($flexible) { $Pool.Size } else { [long]($target * $bytesPerTiB) }
        VolumePlan = $plan
    }
}

function Update-AnfPoolBudget {
    param([object]$Pool, [object]$Resize)

    if (Test-AnfFlexibleServiceLevel -ServiceLevel $Pool.ServiceLevel) {
        Update-AnfFslPoolThroughput -PoolResourceId $Pool.Id -TargetThroughputMibps $Resize.Budget
    } else {
        Update-AnfPoolSize -PoolResourceId $Pool.Id -TargetSizeBytes $Resize.SizeBytes
    }
}

Write-Output "Authenticating to Azure..."
try {
    $null = Disable-AzContextAutosave -Scope Process -ErrorAction Stop
    $signIn = @{ ErrorAction = 'Stop' }
    if ($azureEnvironment) {
        $signIn.Environment = $azureEnvironment
    }
    if ($runningInAutomation) {
        $null = Connect-AzAccount @signIn -Identity
    } else {
        $currentContext = Get-AzContext -ErrorAction SilentlyContinue
        $targetTenant = $tenantId -and $tenantId -ne 'xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx'
        if (-not $currentContext.Account.Id -or
            ($targetTenant -and $currentContext.Tenant.Id -ne $tenantId) -or
            ($azureEnvironment -and $currentContext.Environment.Name -ne $azureEnvironment)) {
            if ($targetTenant) {
                $signIn.TenantId = $tenantId
            }
            $null = Connect-AzAccount @signIn -UseDeviceAuthentication
        }
    }
} catch {
    throw "Azure authentication failed: $($_.Exception.Message)"
}

$failedCapacityPools = @()
foreach ($anfTarget in $anfTargets) {
try {
    $subscriptionId = $anfTarget.SubscriptionId
    $resourceGroupName = $anfTarget.ResourceGroupName
    $anfAccountName = $anfTarget.AccountName
    $anfPoolName = $anfTarget.PoolName

    Write-Output ""
    Write-Output ("=" * 100)
    Write-Output "Processing capacity pool: $($anfTarget.CapacityPoolResourceId)"

    try {
        $null = Set-AzContext -SubscriptionId $subscriptionId -ErrorAction Stop
    } catch {
        throw "Failed to set Azure context to target subscription '$subscriptionId': $($_.Exception.Message)"
    }

    $null = Get-AnfAccount -SubscriptionId $subscriptionId -ResourceGroupName $resourceGroupName -AccountName $anfAccountName
    $anfPool = Get-AnfPool -SubscriptionId $subscriptionId -ResourceGroupName $resourceGroupName -AccountName $anfAccountName -PoolName $anfPoolName
    $isFlexibleServiceLevel = Test-AnfFlexibleServiceLevel -ServiceLevel $anfPool.ServiceLevel

    Write-Output "Pool details: ServiceLevel=$($anfPool.ServiceLevel); QoS=$($anfPool.QosType); SizeGiB=$([math]::Round($anfPool.Size / $bytesPerGiB, 0)); TotalThroughputMibps=$($anfPool.TotalThroughputMibps)"

    $needsManualConversion = $anfPool.QosType -ne 'Manual'
    if ($needsManualConversion -and ($anfPool.QosType -ne 'Auto' -or $isFlexibleServiceLevel -or -not (Test-AnfYes $convertToManualMode))) {
        throw "Pool '$anfPoolName' requires supported Manual QoS. Current QoS: $($anfPool.QosType)."
    }

    $poolBudget = Get-AnfPoolThroughputBudgetMibps -Pool $anfPool
    $volumes = @(Get-AnfVolumes -SubscriptionId $subscriptionId -ResourceGroupName $resourceGroupName -AccountName $anfAccountName -PoolName $anfPoolName)
    $managed = @($volumes | Where-Object { -not (Test-AnfTagMatch -Tags $_.Tags -TagKey $excludeTagKey -TagValue $excludeTagValue) })
    if ($managed.Count -eq 0) {
        Write-Output "No managed volumes in pool '$anfPoolName'."
        continue
    }

    $excluded = @($volumes | Where-Object { Test-AnfTagMatch -Tags $_.Tags -TagKey $excludeTagKey -TagValue $excludeTagValue })
    if ($needsManualConversion) {
        $classicRate = Get-AnfClassicManualThroughputPerTiB -ServiceLevel $anfPool.ServiceLevel
        foreach ($volume in $excluded) {
            $volume.ThroughputMibps = $volume.UsageThreshold / $bytesPerTiB * $classicRate
        }
    }
    $reserved = [int][math]::Ceiling(($excluded | Measure-Object -Property ThroughputMibps -Sum).Sum)
    $inputs = @(foreach ($volume in $managed) {
        $current = $volume.ThroughputMibps
        if ($needsManualConversion) {
            $current = $volume.UsageThreshold / $bytesPerTiB * (Get-AnfClassicManualThroughputPerTiB -ServiceLevel $anfPool.ServiceLevel)
        }

        $performance = @(Get-AnfMetricAverageValues -ResourceId $volume.Id -MetricName 'TotalThroughput' -LookBackHours $performanceLookBackHours)
        $limits = @(Get-AnfMetricAverageValues -ResourceId $volume.Id -MetricName 'throughputLimitReached' -LookBackHours $selfLevelingLookBackHours)
        [pscustomobject]@{
            ShortName = $volume.Name
            VolumeId = $volume.Id
            SizeGiB = $volume.UsageThreshold / $bytesPerGiB
            CurrentThroughputMibps = $current
            ThroughputMetric = [double]($performance | Measure-Object -Average).Average
            ThroughputLimitMetric = [double]($limits | Measure-Object -Average).Average
            CleanLastNFullDays = Test-AnfMetricCleanForWindows -VolumeResourceId $volume.Id -CleanWindowDays $decreaseRequiredCleanDays -Allowance $throughputLimitMetricAllowance
        }
    })

    # Ignore the open interval and leave one more interval for metric ingestion.
    $now = [datetime]::UtcNow
    $metricEnd = $now.Date.AddMinutes(5 * [math]::Floor($now.TimeOfDay.TotalMinutes / 5) - 5)
    $telemetry = Get-AnfPoolTelemetry -Volumes $volumes -Hours $growthHours -EndTimeUtc $metricEnd
    $limited = @($inputs | Where-Object {
        $limits = $telemetry.Volume[$_.VolumeId].Limits
        $limits.Count -gt 0 -and @($limits.Values | Where-Object { $_ -gt 0 }).Count / $limits.Count -gt ($limitPercent / 100)
    })
    $busyWhileLimited = @($limited | Where-Object {
        $limits = $telemetry.Volume[$_.VolumeId].Limits
        @($limits.Keys | Where-Object { $limits[$_] -gt 0 -and $telemetry.PoolThroughput[$_] -ge ($busyPercent / 100) * $poolBudget }).Count / $limits.Count -gt ($limitPercent / 100)
    })
    if ($limited.Count -gt 0 -and $busyWhileLimited.Count -eq 0) {
        Write-Output 'Volumes are hitting throughput limits while the pool has headroom. Reviewing alternate allocation modes.'
        Write-AnfShadowPlans -ActiveMode $mode -Volumes $inputs -Budget ($poolBudget - $reserved) -Telemetry $telemetry -ConstrainedIds $limited.VolumeId
    }

    $plan = @(Get-AnfModePlan -Mode $mode -Volumes $inputs -Budget ($poolBudget - $reserved))
    $resize = $null
    $sizeTiB = [int]($anfPool.Size / $bytesPerTiB)
    $classicCeiling = 2048
    if ($isFlexibleServiceLevel) {
        Write-Output "Azure growth ceiling for this FSL pool: $($sizeTiB * 640) MiB/s."
    } else {
        if (Test-AnfYes $scalePools) {
            $classicCeiling = Get-AnfClassicGrowthCeiling -Pool $anfPool -SubscriptionId $subscriptionId
        }
        Write-Output "Azure growth ceiling hint for this classic pool: $classicCeiling TiB. Azure enforces regional quota on resize."
    }
    if ((Test-AnfYes $scalePools) -and -not $needsManualConversion -and $telemetry.Complete) {
        $growFor = @($busyWhileLimited | ForEach-Object VolumeId)
        if ($mode -eq 'SelfLeveling') {
            $growFor = @()
            # Give a useful redistribution the next run before purchasing capacity.
            $canRebalance = @($plan | Where-Object { $_.VolumeId -in $limited.VolumeId -and $_.NetChangeInThroughputMibps -ge 1 }).Count -gt 0 -and
                ($plan | Measure-Object -Property NewThroughputMibps -Sum).Sum + $reserved -le $poolBudget
            if ($limited.Count -eq $managed.Count -and -not $canRebalance) {
                $growFor = @($limited | ForEach-Object VolumeId)
            }
        }

        $shrinkTelemetry = $null
        if ($growFor.Count -eq 0 -and $limited.Count -eq 0) {
            $history = Get-AnfPoolTelemetry -Volumes $volumes -Hours ($shrinkDays * 24) -EndTimeUtc $metricEnd
            if ($history.Complete) {
                $hadThrottling = @($history.Volume.Values | Where-Object { @($_.Limits.Values | Where-Object { $_ -gt 0 }).Count -gt 0 }).Count -gt 0
                $peak = Get-AnfPercentile -Values @($history.PoolThroughput.Values) -Percentile 95
                if (-not $hadThrottling -and $peak -lt $poolBudget * $shrinkPercent / 100) {
                    $shrinkTelemetry = $history
                }
            }
        }
        $resize = Get-AnfResizeCandidate -Pool $anfPool -AllVolumes $volumes -Inputs $inputs -Budget $poolBudget -Reserved $reserved -GrowFor $growFor -ShrinkTelemetry $shrinkTelemetry -ClassicCeilingTiB $classicCeiling
        if ($resize) {
            Write-Output "Pool resize planned: $poolBudget -> $($resize.Budget) MiB/s."
            $plan = $resize.VolumePlan
        }
    } elseif (Test-AnfYes $scalePools) {
        Write-Output 'Pool resize held pending complete telemetry and Manual QoS.'
    }

    if (($plan | Measure-Object -Property NewThroughputMibps -Sum).Sum + $reserved -gt $(if ($resize) { $resize.Budget } else { $poolBudget })) {
        Write-Warning "The protected allocations do not fit in the planned pool budget. Holding changes for '$anfPoolName'."
        continue
    }

    $plan | Format-Table ShortName, CurrentThroughputMibps, NewThroughputMibps, NetChangeInThroughputMibps
    if (Test-AnfYes $testMode) {
        if ($needsManualConversion) {
            Write-Output "TEST MODE: Pool '$anfPoolName' would be converted to Manual QoS."
        }
        continue
    }

    if ($needsManualConversion) {
        Update-AnfPoolQosTypeManual -PoolResourceId $anfPool.Id
        Write-Output 'Manual QoS conversion submitted. The next run will read the resulting volume allocations before updating throughput.'
        continue
    }

    $poolLookup = @{
        SubscriptionId = $subscriptionId
        ResourceGroupName = $resourceGroupName
        AccountName = $anfAccountName
        PoolName = $anfPoolName
    }
    if ($resize -and $resize.Budget -gt $poolBudget) {
        Update-AnfPoolBudget -Pool $anfPool -Resize $resize
        $anfPool = Wait-AnfPoolThroughputBudget @poolLookup -TargetPoolThroughputMibps $resize.Budget
    }

    foreach ($row in $plan | Where-Object { $_.NewThroughputMibps -ne $_.CurrentThroughputMibps } | Sort-Object NetChangeInThroughputMibps, ShortName) {
        Update-AnfVolumeThroughput -VolumeResourceId $row.VolumeId -TargetThroughputMibps $row.NewThroughputMibps
        Wait-AnfVolumeThroughput -VolumeResourceId $row.VolumeId -TargetThroughputMibps $row.NewThroughputMibps
    }

    if ($resize -and $resize.Budget -lt $poolBudget) {
        $confirmed = @(Get-AnfVolumes @poolLookup)
        $actual = @{}
        foreach ($volume in $confirmed) {
            $actual[$volume.Id] = $volume
        }
        $unconfirmed = @($plan | Where-Object {
            -not $actual.ContainsKey($_.VolumeId) -or $actual[$_.VolumeId].ThroughputMibps -ne $_.NewThroughputMibps -or
                $actual[$_.VolumeId].Raw.properties.provisioningState -ne 'Succeeded'
        })
        $volumeSetChanged = @($volumes | Where-Object { -not $actual.ContainsKey($_.Id) }).Count -gt 0
        $capacityInUse = ($confirmed | Measure-Object -Property UsageThreshold -Sum).Sum
        $classicStorageUnsafe = -not $isFlexibleServiceLevel -and (
            $capacityInUse -gt $resize.SizeBytes -or
            @($confirmed | Where-Object { $_.UsageThreshold -le 0 -or
                ($resize.SizeBytes -lt 4 * $bytesPerTiB -and $_.Raw.properties.networkFeatures -ne 'Standard') }).Count -gt 0
        )
        if ($volumeSetChanged -or $classicStorageUnsafe) {
            Write-Warning 'Pool shrink deferred because the volume inventory or storage requirements changed.'
            continue
        }
        if ($unconfirmed.Count -gt 0 -or $confirmed.Count -ne $volumes.Count -or
            ($confirmed | Measure-Object -Property ThroughputMibps -Sum).Sum -gt $resize.Budget) {
            Write-Warning 'Pool shrink deferred until Azure confirms the volume allocations.'
            continue
        }
        try {
            Update-AnfPoolBudget -Pool $anfPool -Resize $resize
        } catch {
            if ($isFlexibleServiceLevel -and $_.Exception.Message -match 'cool.?down|24.hour') {
                Write-Warning 'FSL shrink deferred because Azure enforces a 24-hour cooldown after any throughput change.'
                continue
            }
            throw
        }
        $null = Wait-AnfPoolThroughputBudget @poolLookup -TargetPoolThroughputMibps $resize.Budget
    }
}
catch {
    Write-Warning "Failed processing capacity pool '$($anfTarget.CapacityPoolResourceId)': $($_.Exception.Message)"
    $failedCapacityPools += [PSCustomObject]@{
        CapacityPoolResourceId = $anfTarget.CapacityPoolResourceId
        Error = $_.Exception.Message
    }
}
}

if ($failedCapacityPools.Count -gt 0) {
    Write-Error "One or more capacity pools failed: $($failedCapacityPools.CapacityPoolResourceId -join ', ')"
    throw "ANF QoS failed for $($failedCapacityPools.Count) pool(s)."
}

Write-Output "ANF QoS completed."
