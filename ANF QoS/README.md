# ANF QoS Autoscale

One PowerShell 7.2 runbook manages volume throughput in Azure NetApp Files Manual QoS capacity pools. Select a mode when you deploy. You can change it later through the `ANF_QosMode` Automation variable without renaming the runbook, schedule, or Automation Account. Each capacity pool is evaluated independently.

| Deploy preset | `ANF_QosMode` | Allocation |
| --- | --- | --- |
| [Self Leveling](../ANF%20QoS%20Self%20Leveling/README.md) | `SelfLeveling` | Moves available throughput toward volumes reporting throughput limit events. |
| [Performance](../ANF%20QoS%20Performance/README.md) | `Performance` | Weights allocations by historical average volume throughput. Uses provisioned volume size when aggregate recorded demand is zero. |
| [Mimic Auto](../ANF%20QoS%20Mimic%20Auto/README.md) | `MimicAuto` | Weights allocations by provisioned volume size. |
| [Volume Equity](../ANF%20QoS%20Volume%20Equity/README.md) | `VolumeEquity` | Gives managed volumes equal shares, with whole-MiB/s rounding. |

Each preset provides Azure Commercial and Azure Government buttons. Both use the [shared template](deploy/azuredeploy.json), which installs `Az.Accounts`, creates a daily schedule, and assigns Azure NetApp Files Administrator and Monitoring Reader to the Automation Account managed identity at the initial ANF account scope. Grant the same target-account permissions for any additional pools. The deployment operator must have permission to create the role assignments.

## Configuration and preview

Use **Automation Account > Shared Resources > Variables**. For a local run, set environment variables with the same names before running [ANF-QoS-Autoscale.ps1](ANF-QoS-Autoscale.ps1) in an authenticated PowerShell session with `Az.Accounts`.

| Variable | Default | Effect |
| --- | --- | --- |
| `ANF_QosMode` | Selected preset | Chooses the active allocator. Only the active mode can apply changes. |
| `ANF_CapacityPoolResourceId` | Required | One or more full Azure capacity pool resource IDs, separated by commas, semicolons, or newlines. |
| `ANF_TenantId` | Deployment tenant | Azure tenant for local authentication. |
| `ANF_AzureEnvironment` | Deployment cloud | Set to `AzureCloud` for Commercial or `AzureUSGovernment` for Government when upgrading an existing Automation Account. A local run can reuse its signed-in cloud when this variable is unset. |
| `ANF_TestMode` | `Yes` | Shows the selected mode, volume plan, shadow results and any planned pool resize without applying changes. Set to `No` to apply changes. |
| `ANF_ConvertToManualMode` | `Yes` | Allows classic Auto QoS pools to be permanently converted to Manual QoS when applying a plan. FSL requires Manual QoS. |
| `ANF_MinimumThroughputPerVolume` | `1` | Per-volume minimum allocation in MiB/s. |
| `ANF_ThroughputLookBackHours` | `0` | Uses the active mode default. Self Leveling uses 24 hours and Performance uses 168 hours. Set a positive value to override the active mode's window. |
| `ANF_DecreaseRequiredCleanDays` | `3` | Number of clean days required for Self Leveling volume reductions. |
| `ANF_LevelingAgressionPercent` | `10` | Share of movable throughput Self Leveling can redistribute per run. |
| `ANF_ThroughputLimitMetricAllowance` | `0` | Self Leveling allowance for the average throughput-limit metric, expressed as a fraction from 0 to 1. |
| `ANF_ExcludeTagKey` / `ANF_ExcludeTagValue` | Blank / `true` | A blank key resolves to `ExcludeFromAnfQos` followed by the active mode name. Set a fixed key to keep the same exclusions when changing modes. Excluded volumes retain their throughput, which is reserved in every simulation. |

When managed volumes repeatedly hit a throughput limit while the pool has headroom, the runbook can compare all three alternate modes in the same budget using the current pool's telemetry and exclusions. It reports a recommendation only if the proposed allocations would help the affected volumes and leave headroom elsewhere. Review the resulting allocations and set `ANF_QosMode` manually if you want to switch. Missing telemetry prevents recommendations that rely on it.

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

## Upgrade an existing Automation Account

Upgrade in place to keep the account identity, existing Automation variables, and schedule. The same steps apply in Azure Commercial and Azure Government.

1. Record the legacy runbook’s mode, current variables, and schedule name. Pause or detach the legacy runbook’s schedule and wait for any queued or running legacy jobs targeting these pools to finish.
2. In the existing account, import [ANF-QoS-Autoscale.ps1](ANF-QoS-Autoscale.ps1) as a PowerShell 7.2 runbook named `ANF-QoS-Autoscale`, then publish it. Check that `Az.Accounts` is installed and that the managed identity has both roles on every configured ANF account.
3. Set `ANF_QosMode` to the matching legacy policy. Keep your pool IDs and compatible policy settings. To preserve a legacy volume exclusion when moving to another mode, set its tag key explicitly. Set `ANF_EnablePoolScaling=No` and `ANF_TestMode=Yes` for the first run.
4. Start a preview and review the planned settings and volume allocations. Verify the previous runbook has no live jobs or schedule links for these pools. Link the existing schedule to the unified runbook and restore the schedule to its prior enabled state.
5. When preview matches expectations, restore your previous Test Mode setting. Enable pool scaling separately after configuring growth ceilings. To roll back, pause or detach the unified runbook first and wait for its jobs to finish before restoring the legacy link.

The [pre-consolidation source](https://github.com/tvanroo/public-anf-toolbox/tree/5c9d38d) is available if you need to recover a removed legacy runbook for rollback.
