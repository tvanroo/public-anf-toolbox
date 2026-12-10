# ANF QoS Performance

## Warning

**Important Notice:**

This repository is published publicly as a resource for other Azure NetApp Files (ANF) and Azure specialists. However, please be aware of the following:

1. **Unofficial Content:** Nothing in this repository is official, supported, or fully tested. This content is my own personal work and is not warranted in any way.
2. **No Endorsement:** While I work for NetApp, none of this content is officially from NetApp nor Microsoft, nor is it endorsed or supported by NetApp or Microsoft.
3. **Use at Your Own Risk:** Please use good judgment, test anything you'll run, and ensure you fully understand any code or scripts you use from this repository.

By using any content from this repository, you acknowledge that you do so at your own risk and that you are solely responsible for any consequences that may arise.

## Download And Deployment

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Ftvanroo%2Fpublic-anf-toolbox%2Fmain%2FANF%2520QoS%2520Performance%2Fdeploy%2Fazuredeploy.json)
[![Deploy to Azure Gov](deploy/deploytoazuregov.svg)](https://portal.azure.us/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Ftvanroo%2Fpublic-anf-toolbox%2Fmain%2FANF%2520QoS%2520Performance%2Fdeploy%2Fazuredeploy-gov.json)

Both buttons preselect `Performance` in the [unified QoS runbook](../ANF%20QoS/README.md). To change policies later, edit `ANF_QosMode` in the Automation Account. The same runbook and schedule serve all modes.

[Download the unified runbook](../ANF%20QoS/ANF-QoS-Autoscale.ps1).

This mode assigns Manual QoS volume throughput based on historical average throughput usage metrics.

The deployment buttons create an Azure Automation Account, import the runbook on the PowerShell 7.2 runtime, create editable `ANF_*` Automation variables, assign the managed identity `Azure NetApp Files Administrator` and `Monitoring Reader` at the target ANF account scope derived from the capacity pool Resource ID, and schedule the runbook daily. The Automation Account is deployed into the resource group selected in the portal. The RBAC assignment is deployed separately into the ANF account resource group parsed from `capacityPoolResourceId`, so the ANF account does not need to be in the same resource group as the Automation Account.

The runbook only requires `Az.Accounts`. ANF resource reads/writes and volume metric reads are handled through ARM REST APIs so the runbook can run on the PowerShell 7.2 Automation runtime without depending on older ANF-specific modules or `Az.Monitor`.

The standard ARM deployment experience still provides subscription and resource group pickers for the Automation Account deployment scope. For the ANF target, copy the capacity pool Resource ID from Azure and paste it into `capacityPoolResourceId`; the runbook derives the subscription, resource group, ANF account, and pool names from that single value.

![ANF QoS Performance metric-weighted throughput allocation](media/qos-performance-behavior.png)

## When This Script Applies

This script supports Standard, Premium, Ultra, and Flexible Service Level capacity pools.

The runbook calculates a per-pool throughput budget, assigns each volume a configurable minimum throughput floor, and distributes the remaining throughput in proportion to each volume's historical average throughput during the configured lookback window. The result is a Manual QoS allocation that follows observed workload demand rather than provisioned capacity alone.

For Standard, Premium, and Ultra pools, available pool throughput is derived from pool capacity using the fixed service-level rates: Standard `16`, Premium `64`, and Ultra `128` MiB/s per TiB.

For Flexible Service Level pools, capacity and throughput are independent. FSL uses the current manual pool throughput as the performance budget. Pool scaling is disabled by default. See the optional scaling settings below to preview or enable changes to purchased throughput.

If no `TotalThroughput` metric data is available for the volumes in the lookback window, the runbook falls back to provisioned volume size so the pool can still be allocated deterministically.

## Current Settings

Settings can be supplied as Azure Automation variables or as Cloud Shell/local process environment variables using the same `ANF_*` names.

| Setting | Default | Used for |
| --- | --- | --- |
| `ANF_QosMode` | `Performance` | Selects the active mode. The deployment preset sets this value. |
| `ANF_AzureEnvironment` | deployment cloud | Azure environment for authentication. |
| `ANF_TenantId` | deployment tenant | Optional tenant selection. |
| `ANF_CapacityPoolResourceId` | required | One or more target capacity pool Resource IDs. The deployment asks for one initial pool; after deployment, this Automation variable can be edited to include multiple IDs separated by new lines, semicolons, or commas. |
| `ANF_TestMode` | `Yes` | `Yes` previews only; `No` applies QoS conversion and volume throughput updates. This must be `No` before any live changes are written. |
| `ANF_MinimumThroughputPerVolume` | `1` | Minimum throughput floor in MiB/s assigned to every managed volume before the remaining pool throughput is distributed proportionally. |
| `ANF_ThroughputLookBackHours` | `0` (168 hours in Performance) | Number of hours of `TotalThroughput` metric history used to weight the allocation. |
| `ANF_ConvertToManualMode` | `Yes` | For classic Standard, Premium, and Ultra pools, `Yes` converts Auto QoS pools to Manual QoS before applying explicit volume throughput. In test mode, the conversion is only reported. |
| `ANF_ExcludeTagKey` / `ANF_ExcludeTagValue` | `ExcludeFromAnfQosPerformance` / `true` | Excludes tagged volumes and reserves their assigned throughput. |

## Behavior

- The runbook detects each pool's service level and QoS type before making a plan.
- Standard, Premium, and Ultra throughput rates are fixed in code and are not user inputs.
- Flexible Service Level pools must already use Manual QoS because FSL does not support Auto QoS.
- Classic Auto QoS pools are converted to Manual QoS in live mode when `ANF_ConvertToManualMode` is `Yes`.
- Every managed volume receives at least `ANF_MinimumThroughputPerVolume`.
- Remaining pool throughput is allocated by historical average `TotalThroughput` over `ANF_ThroughputLookBackHours`.
- If the metric window has no usable throughput data, allocation falls back to provisioned volume size.
- Decreases are applied before increases so throughput is freed before being reassigned elsewhere in the same pool.
- Empty pools are skipped.
- Re-runs inspect current pool and volume throughput before acting, so repeated runs only apply changes that are still needed.

## Multiple Pools

To manage more than one capacity pool from the same Automation Account, edit `ANF_CapacityPoolResourceId` after deployment and paste each full capacity pool Resource ID into the value. Separate multiple IDs with new lines, semicolons, or commas. Commas are often the easiest option when editing the value directly in Azure Portal.

Each capacity pool is processed independently. For every configured pool, the runbook re-reads the subscription, resource group, ANF account, pool, service level, QoS type, current pool throughput, volume list, current volume throughput, and volume metrics before calculating changes. There is no capacity, throughput, service-level, metric, or volume math shared across pools.

The policy variables above are shared across all pools in the same Automation Account. Deploy a second Automation Account when different pools need different minimum throughput, lookback window, or conversion policy.

The initial deployment assigns the Automation Account managed identity to the ANF account parsed from the Resource ID entered during deployment. If you later add pool Resource IDs from other ANF accounts or subscriptions, grant that same managed identity `Azure NetApp Files Administrator` and `Monitoring Reader` on each additional target ANF account before expecting those pools to run successfully.

## Permissions

The deployer must be allowed to deploy into the target ANF account resource group and create role assignments at the target ANF account scope, for example through Owner or User Access Administrator permissions plus deployment rights on that resource group. Without `Microsoft.Authorization/roleAssignments/write` on that target scope, the Automation Account can still be created but automatic RBAC assignment will fail.

`Monitoring Reader` is required because the runbook reads `TotalThroughput` metrics through the ARM metrics endpoint.

## GA Safety Notes

- The script defaults to test mode. `ANF_TestMode` must be set to `No` before QoS conversion or volume throughput changes are applied.
- Local defaults are placeholders. Set `ANF_CapacityPoolResourceId` before running against real ANF resources.
- Pool scaling starts disabled. Test Mode previews pool resize decisions and shadow allocations before you enable live changes.

## Manual Run

From this mode’s directory in Cloud Shell or PowerShell with `Az.Accounts`, set the target pool and run a preview:

```powershell
$env:ANF_QosMode = "Performance"
$env:ANF_CapacityPoolResourceId = "/subscriptions/<sub>/resourceGroups/<rg>/providers/Microsoft.NetApp/netAppAccounts/<account>/capacityPools/<pool>"
$env:ANF_TestMode = "Yes"
pwsh "../ANF QoS/ANF-QoS-Autoscale.ps1"
```

Review the plan before setting `ANF_TestMode` to `No`.

## Shadow comparisons

When managed volumes repeatedly hit throughput limits while the pool has headroom, the runbook compares the other three modes using the same pool budget and telemetry. If another mode would improve the constrained volumes’ allocations without shifting the bottleneck, the job output recommends it. Review the proposed shares and change `ANF_QosMode` manually if they fit your workloads.

## Optional pool scaling

Pool scaling is disabled by default in every mode, including for upgrades from the legacy Self Leveling script. Enable it separately from live volume changes.

| Variable | Default | Effect |
| --- | --- | --- |
| `ANF_EnablePoolScaling` | `No` | Set to `Yes` to calculate pool resizes. Test Mode still controls whether updates execute. |
| `ANF_PoolGrowthCeilings` | `{}` | JSON object keyed by full capacity pool resource ID. Set an integer in TiB for a classic pool or MiB/s for an FSL pool. Growth requires a ceiling for that pool. |
| `ANF_PoolGrowthLookBackHours` | `24` | Observation window for growth decisions. |
| `ANF_PoolGrowthLimitHitPercent` | `5` | Growth requires limit hits in more than this percentage of observed intervals. Self Leveling requires all managed volumes to qualify after available redistribution. The other modes need at least one volume to qualify during busy pool intervals. |
| `ANF_PoolGrowthUtilizationPercent` | `85` | Defines a busy pool interval for Performance, Mimic Auto, and Volume Equity. |
| `ANF_PoolShrinkCleanDays` | `3` | Number of clean days required before considering a pool decrease. |
| `ANF_PoolShrinkUtilizationPercent` | `50` | The measured 95th-percentile pool utilization must be below this value to consider a decrease. |
| `ANF_PostShrinkVolumeUtilizationPercent` | `75` | The recent sustained peak must fit at or below this percentage of each proposed volume allocation. The smaller pool must also pass the aggregate demand check. |

For a single classic pool, an example ceiling is `{"/subscriptions/<id>/resourceGroups/<group>/providers/Microsoft.NetApp/netAppAccounts/<account>/capacityPools/<pool>":8}`. This limits automatic growth to 8 TiB. Preview prints the Azure ceiling so you can explicitly enter that value when you want growth up to the service limit. The published classic maximum is 2,048 TiB per pool. A subscription’s regional quota can restrict it further. When the runbook can read regional usage, it shows the lower effective limit. Otherwise it shows the published limit, and Azure checks the regional quota on every resize. For FSL, the limit hint is 640 MiB/s multiplied by the pool size in TiB, and the minimum is 128 MiB/s. [Azure NetApp Files resource limits](https://learn.microsoft.com/azure/azure-netapp-files/azure-netapp-files-resource-limits)

Classic resizing uses 1 TiB steps. Standard adds or removes 16 MiB/s per TiB, Premium 64, and Ultra 128. A shrink is held if the next step cannot accommodate provisioned volume capacity, excluded throughput, or workload headroom. For example, an Ultra pool at 4 TiB provides 512 MiB/s. If the allocator needs 410 MiB/s to keep enough headroom, the pool remains at 4 TiB because 3 TiB would provide 384 MiB/s. FSL changes purchased throughput in whole MiB/s while retaining the existing pool capacity. Azure can defer FSL decreases for 24 hours after any throughput change. [Azure pool sizing and cooldown](https://learn.microsoft.com/azure/azure-netapp-files/azure-netapp-files-set-up-capacity-pool)

The runbook checks a proposed increase before changing volume allocations. It verifies volume allocations have settled before submitting a pool decrease. Missing telemetry blocks automatic pool resizing. Review job output before turning off Test Mode.

See the [upgrade instructions](../ANF%20QoS/README.md#upgrade-an-existing-automation-account) to preserve an existing Automation Account, variables, and schedule.
