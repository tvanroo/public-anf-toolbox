# ANF QoS Self Leveling

This script reallocates Azure NetApp Files Manual QoS volume throughput based on the `throughputLimitReached` metric. It supports Standard, Premium, Ultra, and Flexible Service Level capacity pools from one script.

![ANF QoS Self Leveling behavior](media/qos-self-leveling-behavior.png)

## Video Demo

The video shows the original Self Leveling deployment. Use the buttons below for the unified runbook.

[![ANF QoS Self Leveling video demo](https://i.ytimg.com/vi/rBnVoKb-6zA/hqdefault.jpg)](https://www.youtube.com/embed/rBnVoKb-6zA?si=8EylTO078IEgq-IH&autoplay=0)

## Deploy

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Ftvanroo%2Fpublic-anf-toolbox%2Fmain%2FANF%2520QoS%2520Self%2520Leveling%2Fdeploy%2Fazuredeploy.json)
[![Deploy to Azure Gov](deploy/deploytoazuregov.svg)](https://portal.azure.us/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Ftvanroo%2Fpublic-anf-toolbox%2Fmain%2FANF%2520QoS%2520Self%2520Leveling%2Fdeploy%2Fazuredeploy-gov.json)

Both buttons preselect `SelfLeveling` in the [unified QoS runbook](../ANF%20QoS/README.md). To change policies later, edit `ANF_QosMode` in the Automation Account. The same runbook and schedule serve all modes.

Template files:

- `ANF QoS Self Leveling/deploy/azuredeploy.json`
- `ANF QoS Self Leveling/deploy/azuredeploy-gov.json`

The deployment creates an Azure Automation Account, imports the PowerShell 7.2 runbook, installs `Az.Accounts`, creates the runbook schedule, and grants the managed identity Azure NetApp Files Administrator plus Monitoring Reader on the ANF account that owns the initial target pool.

If you add capacity pools from other ANF accounts after deployment, grant the same managed identity permissions on each additional ANF account.

## Behavior

Each capacity pool is processed independently. Service level, QoS mode, current throughput, volume metrics, and all allocation math are evaluated per pool with no cross-pool assumptions.

Classic service levels use fixed pool throughput rates:

- Standard: 16 MiB/s per TiB
- Premium: 64 MiB/s per TiB
- Ultra: 128 MiB/s per TiB

The planner reserves throughput currently assigned to excluded volumes before calculating managed-volume targets. Excluded volumes are never changed by this runbook.

Managed volumes consume the full remaining throughput budget for the pool. If metric pressure only requires a small amount of throughput, the unused budget is still redistributed across managed volumes instead of being left idle.

Pool scaling is disabled by default. With scaling enabled, Self Leveling considers a pool increase after rebalancing within the existing budget and only when all managed volumes exceed the configured limit-hit threshold. A pool decrease also requires a clean observation window and enough headroom at the smaller budget.

Auto QoS classic pools can be converted to Manual QoS when `ANF_ConvertToManualMode` is `Yes`. In test mode, conversion and throughput changes are only reported.

## Post-Deployment Variables

Edit variables in **Automation Account > Shared Resources > Variables**.

| Variable | Default | Impact |
| --- | --- | --- |
| `ANF_QosMode` | `SelfLeveling` | Selects the active mode. The deployment preset sets this value. |
| `ANF_AzureEnvironment` | deployment cloud | Azure environment for authentication. |
| `ANF_CapacityPoolResourceId` | required | One or more full capacity pool Resource IDs. Separate multiple IDs with new lines, semicolons, or commas. |
| `ANF_TestMode` | `Yes` | `Yes` previews work only. Change to `No` before expecting live throughput or QoS changes. |
| `ANF_TenantId` | tenant from deployment | Tenant used for managed identity or device authentication context. |
| `ANF_ConvertToManualMode` | `Yes` | Allows classic Standard/Premium/Ultra Auto QoS pools to be converted to Manual QoS. FSL already requires Manual QoS. |
| `ANF_MinimumThroughputPerVolume` | `1` | Per-volume throughput floor in MiB/s. |
| `ANF_ThroughputLookBackHours` | `0` (24 hours in Self Leveling) | Lookback window for `throughputLimitReached` pressure. |
| `ANF_DecreaseRequiredCleanDays` | `3` | Number of clean trailing 24-hour windows required before a volume throughput decrease is allowed. |
| `ANF_LevelingAgressionPercent` | `10` | Percent of movable throughput shifted per run. The spelling preserves the original script variable name. |
| `ANF_ThroughputLimitMetricAllowance` | `0` | Maximum acceptable average `throughputLimitReached` value before a volume is considered constrained. |
| `ANF_ExcludeTagKey` | Blank (uses `ExcludeFromAnfQosSelfLeveling`) | Tag key used to exclude volumes. |
| `ANF_ExcludeTagValue` | `true` | Tag value used with `ANF_ExcludeTagKey`. |

## Multiple Pools

`ANF_CapacityPoolResourceId` accepts multiple pool IDs without changing the deployment interface:

```text
/subscriptions/<sub>/resourceGroups/<rg>/providers/Microsoft.NetApp/netAppAccounts/<account>/capacityPools/<pool-a>
/subscriptions/<sub>/resourceGroups/<rg>/providers/Microsoft.NetApp/netAppAccounts/<account>/capacityPools/<pool-b>
```

Commas and semicolons are also accepted. Shared tuning variables are reused across all configured pools; deploy a separate Automation Account if different pools need different thresholds or aggressiveness.

## Manual Run

From this mode’s directory in Cloud Shell or PowerShell with `Az.Accounts`:

```powershell
$env:ANF_QosMode = "SelfLeveling"
$env:ANF_TenantId = "<tenant-id>"
$env:ANF_CapacityPoolResourceId = "/subscriptions/<sub>/resourceGroups/<rg>/providers/Microsoft.NetApp/netAppAccounts/<account>/capacityPools/<pool>"
$env:ANF_TestMode = "Yes"
pwsh "../ANF QoS/ANF-QoS-Autoscale.ps1"
```

Review the table output first. Set `ANF_TestMode` to `No` only after the planned changes match expectations.

## Notes

- Volumes tagged with `ExcludeFromAnfQosSelfLeveling=true` are ignored and their throughput remains reserved from the managed budget.
- If all volumes are excluded or a pool has no volumes, that pool is skipped.
- Unused managed throughput is redistributed to managed volumes proportionally, with metric pressure taking precedence when `throughputLimitReached` is present.
- An enabled pool increase is verified before volume throughput increases. Volume allocations are verified before a pool decrease.
- Decreases require clean metric windows to avoid reducing throughput immediately after transient pressure clears.
- The script uses ARM REST calls so it can run in the PowerShell 7.2 Automation runtime without ANF-specific or monitoring cmdlet modules.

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
