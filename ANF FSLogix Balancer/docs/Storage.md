# Storage controls and recovery

**This candidate contains live write paths. All storage changes start disabled.** Do the first Windows trust and installation checks on the management VM using a read-only Azure identity and synthetic shares. Use one controller per scope. Never point two controllers or a separate scaling runbook at the same resources. The SQLite journal serializes this controller only.

## Verify the package

Extract to a local directory and check the SHA-256 file against the supplied ZIP. In elevated Windows PowerShell, check the seven release files before installing.

```powershell
$files = @(Get-ChildItem -File | Where-Object Extension -In '.exe','.ps1')
if ($files.Count -ne 7) { throw 'Unexpected package contents' }
foreach ($file in $files) {
    $signature = Get-AuthenticodeSignature -FilePath $file.FullName
    if ($signature.Status -ne 'Valid' -or !$signature.TimeStamperCertificate -or
        $signature.SignerCertificate.Subject -notmatch '^CN=vanRoojen LLC,') {
        throw "Check signature and trust on $($file.Name)"
    }
}
```

Check the local trust store, access to certificate revocation services and timestamp trust. The executable publisher is independent of the customer certificate that secures the policy endpoint. Follow the [administrator guide](Administrator.md) to set up discovery. Keep the program files and state directory writable only by the intended identities.

## Authorize one module at a time

In Settings, set the module, its scope and its ceilings. **EnableStorageWrites** is the master switch. Save draft, refresh after discovery, inspect the proposed volume order and choose **Accept / resume** only for a reviewed lab configuration. The discovery deadline and accepted revision must both permit execution. A changed draft withdraws previous acceptance. **Pause** suspends new admissions. Allow any in-flight operation to settle and preserve the journal. Switch off the master before leaving the pilot unattended.

| Module | Additional controls | First isolated exercise |
| --- | --- | --- |
| Volume quota | Capacity = Automatic, MinimumVolumeGiB, MaximumVolumeGiB, CapacityTargetPercent | Increase one quota within confirmed pool headroom. Check throughput is unchanged. |
| Volume throughput | Throughput = Automatic, MinimumVolumeMiBs, MaximumVolumeMiBs, ThroughputTargetPercent | Increase assigned throughput within the pool. Confirm unchanged quota. |
| Pool scaling | ResizePools, MaximumPoolTiB, MaximumPoolMiBs, MaxTotalTiB, MaxPoolCount, MaxFlexibleMiBs | Test a paid step with manual approval. Check limits include all selected pools. |
| Reductions | AllowReductions, ReductionDelayHours, ReserveGiB, ReserveMiBs | Use 168 hours initially. Verify all excluded commitments remain covered. |
| Optimization | OptimizePools, AllowedTiers, PublicRetailPreview, CreatePools | Compare an existing target to a new compatible pool. Validate the old and new IDs. |
| Profile balancing | Placement = Automatic, BalanceProfiles, ExternalProtectionConfirmed, schedule and matching host receipts | Start with one offline disposable user, BatchSize = 1 and AfterSwitch = Review. |
| Batch protection | BatchSnapshots, SnapshotDays, SnapshotReserve | Default off. When enabled, the default expiry is seven days. Verify a restore before testing cleanup. |

Do not switch all modules on together for initial validation. Zero limits grant no expansion. Preserve explicit exclusions and classify every selected volume. Paid pool expansion or creation needs **Approve paid step** against the displayed action unless AllowPaidGrowth was explicitly enabled. Approval expires after 30 minutes and is invalidated by a changed proposal or plan. Quota and rate changes within existing purchased capacity may execute without per-step approval once authorized.

Use the VM managed identity for ARM. Scope roles to the lab. Add volume write only for resizing, the pool-change action and diagnostic settings read for transitions, pool write for creation or resizing, and pool delete only for approved retirement or unused creation cleanup. Snapshot mode requires snapshot read, write and delete. Background preparation uses snapshot read. No volume-delete or host-drain write permission is required. Check effective actions with the target provider before the first write. The SMB identity needs the corresponding file, owner, DACL and audit descriptor access on the pilot shares. Preserve customer storage permissions.

## Protect a profile

1. Pre-create a private **.anf-balancer** directory directly below every managed profile root. Disable inheritance on that directory. Restrict its owner and allowed principals to the controller identity, SYSTEM and built-in Administrators. Verify test users cannot browse or reach staged content directly. Confirm the private path cannot match FSLogix. Do not use writable aliases or reparse points. Test Robocopy /IORATE and /COPY:DAT under the service identity. The controller restores the original security descriptors separately and checks owner, group, access and audit data before publication. A failed readback blocks the switch.
2. Confirm the relevant AVD scope, permissions, user sign-in paths and host policy readbacks. Use a customer-controlled maintenance restriction covering all entry points, including direct access and reconnects. Drain every scoped AVD host and wait for zero sessions. The worker checks the existing drain and sessions again. It cannot set or restore the customer's restrictions. ExternalProtectionConfirmed records the operator's assertion. Keep that protection in place through verification and recovery.
3. Select a time zone, weekdays, start and end, with optional yyyy-MM-dd exceptions. Scheduled enforces the window. Opportunistic uses any existing protected interval. PreferScheduled defers outside the window until a stage approaches expiry. PreferOpportunistic takes the first protected opportunity. The window check estimates time from file size and configured copy rate. It cannot guarantee completion by a deadline.
4. The controller waits for sustained pressure and selects an earlier root in the published order. It checks headroom, profile count and signed-out status. With PrepareOutsideWindow enabled, it may use an existing readable [ANF SMB snapshot](https://learn.microsoft.com/en-us/azure/azure-netapp-files/snapshots-restore-file-client) under ~snapshot from the past day for background preparation. It does not open the live disk for a new balance copy without protection. Unavailable snapshot access can defer work or raise 4600. No automatic creation of preparation snapshots is required.
5. The supported pilot layout is one SID-based directory with one ordinary VHD or VHDX. Alternate streams, reparse points, unsupported identities and unverifiable security descriptors stop processing. The worker compares SHA-256 hashes and security descriptors, including owner and audit entries. It rechecks the source before publication. A changed or active source invalidates its private stage. StageHours defaults to 12. Cleanup requires the journaled directory identity.
6. Optional batch protection creates one controller-owned snapshot on the batch source before the switches. The worker moves the original to private storage and then renames the stage on the destination. These are two filesystem operations. Maintain protection throughout the gap. Check the original and destination paths, security descriptors, effective user access and a persistent marker under desktop and RemoteApp.
7. RemoveAfterVerification is the default original policy. Timed retains it for KeepOriginalDays. Review preserves it for an operator. Automatic cleanup verifies the archived identity and the published folder identity. Keep the master enabled for scheduled cleanup. Pausing, retained copies or unresolved evidence can defer expiry. Review copies require manual reconciliation and can block pool optimization. The controller never merges copies.

## Scaling and optimization behavior

The controller targets 80% utilization initially. Capacity uses measured consumption, a recent daily high and a one-day growth estimate. Throughput uses the selected percentile of daily peaks. The reduction checks include full history and a sustained observation period. Peak throughput limits reductions. Latency and throttling still require independent validation. A controller restart rebuilds metric history. An unavailable metric, partial scope or unreconciled budget holds execution.

The controller first tries a change inside the current allocation. Standard, Premium and Ultra throughput depend on pool size. Flexible can change the pool rate independently. Total and utilized throughput are compared with assigned volumes at scan time and before submission. Cool-access and other unsupported pools remain outside automated pool changes and reductions. Check actual available throughput in the pilot. The service-level comparisons use public retail estimates only.

The optimizer considers compatible spare space and lower estimated price alternatives within a NetApp account. Automatic service-level transfers are limited to Standard, Premium and Ultra. [Azure restrictions](https://learn.microsoft.com/en-us/azure/azure-netapp-files/dynamic-change-volume-service-level) and monitoring dependencies require a compatibility check. Existing volume diagnostic settings block automated transfer. Flexible pools receive in-place changes to capacity and throughput only. The optimizer excludes them from volume transfers and transfer cost comparisons. Check network, quota, protection, subnet and regional eligibility independently before accepting. Refresh external integrations after any volume ARM ID changes.

A plan depending on an empty source pool's retirement normally requires its exact UUID in RetirementApprovals before starting. StartBeforeRetirementApproval can permit earlier work. Retirement still needs that explicit approval. An excluded volume prevents deletion and its allocation is included in the remaining pool floor. Enable ResizePools and AllowReductions to reclaim spare resources. A failed or canceled unused creation can be retired after UnusedPoolHours only when its UUID, ownership tag and empty inventory agree. **Cancel unused pool plan** applies only to an unused controller-created target. A pending Azure request must be reconciled first.

## Recover safely

- Compare the [event IDs](../monitor/README.md), activity view and Azure Activity Log. Back up the stopped service's private state before any repair. Do not edit state to bypass an unresolved intent.
- Every submitted ARM change has a saved intent. A lost response leads to readback on later scans. A confirmed identity and desired state let the controller proceed. A permanent rejection or ambiguous resource requires operator reconciliation. Removing the database can lose ownership and rollback evidence.
- For an interrupted switch, keep all entry points protected. The controller can restore an identified original when publication demonstrably never occurred. If the destination may contain writes, preserve both directories and verify their histories before deciding which is authoritative.
- A snapshot request whose return status is unknown needs independent confirmation. Preserve any unrecognized snapshot. Never infer deletion authority from a name prefix.
- Complete the [pilot checklist](Pilot.md) separately. Passing the offline suite does not establish Windows trust, the behavior of SMB locks, membership in ANF Administrators, live Azure limits or the accuracy of charges.

## Pricing and outage behavior

In **Advanced settings → Scaling**, **Enable public pricing** controls both public sources. The default **Pricing** choice is **StorageCosts**. Select **AzureRetail** to contact only Microsoft. Save and review the new revision before accepting it. A settings format change can also require renewed acceptance after an upgrade. All storage writes remain disabled by default.

Allow outbound HTTPS to storagecosts.cloud and prices.azure.com from the management VM. Only the region is needed. The controller uses a separate unauthenticated client, rejects redirects and sends no customer resource IDs, profile data or credentials. Session hosts never call the pricing services. The [developer handoff](Pricing.md) specifies the exact public feed.

The controller checks all five hourly rates against Azure. Its in-memory cache revalidates the rate card at most 15 minutes after retrieval and refreshes the Azure comparison hourly. A scan reuses a regional result for up to five minutes, subject to expiry. Read the source, verification state, observation time and effective expiry in **Inventory**.

An invalid or unavailable card triggers 4317. An incomplete Azure verification or mismatch triggers 4318. The console labels any single-source estimate. The optimizer holds new pool creation and cost-driven transfers, including resumed ones, until pricing is usable. Paid in-place expansion needs specific approval while price verification is unavailable. Ordinary sync checks, independent profile balancing checks, in-budget volume adjustments, and verified cleanup retain their own safeguards. Missing prices never count as zero. With public pricing disabled the controller skips price requests, cost ranking and automatic paid growth.
