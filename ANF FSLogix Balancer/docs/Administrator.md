# Pilot administrator guide

## Prepare the controller

1. Use an isolated, domain-joined Windows Azure VM with private connectivity to the AVD hosts, domain controllers and selected ANF shares. Use one deployment per independent list. The service supports a single publication scope with one or more AVD host pools that share the order. Confirm DNS, time, SMB access, NIC acceleration and the SMB route.
2. Enable the VM system-assigned managed identity. Grant read access to selected NetApp accounts, pools and volumes, Azure Monitor metrics, AVD host pools, their session hosts and user sessions. Include VM and NIC read access for network checks. Read permissions suffice while all storage actions remain disabled. See [storage controls](Storage.md) before changing permissions. Restrict administrative access to this VM.
3. Use a dedicated domain service user or gMSA with Log on as a service. For a standard same-domain account such as **CONTOSO\svc-fslogix**, use **svc-fslogix** in ANF → Active Directory connections → Administrators. Preserve current entries. If **OpsTeam** exists, the combined field is **OpsTeam,svc-fslogix**. Do not modify the directory join credentials. Resolve the actual account during installation. For a gMSA such as **CONTOSO\svc-fsl$**, verify the VM can retrieve its password and test effective access through a dedicated AD security group. Direct gMSA entry has not been established in this pilot.
4. Confirm the customer’s [ANF profile ACLs](https://learn.microsoft.com/en-us/fslogix/how-to-configure-storage-permissions) with a test user. Directory enumeration as the controller cannot prove individual access. Confirm mapped UNC names against Azure’s mount instructions. The pilot checks the share token and SMB readability. It does not establish that an arbitrary DNS alias serves the specified Azure volume.
5. Arrange a trusted RSA certificate in LocalMachine\My with the private DNS name and digital signature support. Grant this service account read access to the private key for signing. Verify the certificate chain on each host, domain computer authentication for the HTTPS name and a restricted private inbound rule for TCP 8443. The installer reserves an HTTP.sys URL and SNI certificate binding. Check for conflicting bindings before installation.
6. In the signed package directory, run the controller installer from an elevated Windows PowerShell session. Supply the real service account, DNS name and certificate thumbprint. A standard user gets a secure Windows credential prompt. A gMSA uses the trailing dollar sign and no password argument. Use a clean installation for this pilot.

```powershell
.\Install-Controller.ps1 -ServiceAccount 'CONTOSO\svc-fslogix' -DnsName 'balancer.contoso.com' -Thumbprint $CertificateThumbprint
Start-Process "$env:ProgramFiles\ANF Balancer\AnfBalancer.exe" -Verb RunAs
```

The local console uses a restricted named pipe. Run it on the controller as an elevated operator. No remote management endpoint is exposed. The service stores state under ProgramData\AnfBalancer. Keep the directory private and preserve the database across maintenance. The host endpoint accepts authenticated read requests including optional registry observation headers. It cannot change the controller's settings.

## Configure discovery

In **Advanced settings**, use the collection editor on each array. Start with NetApp account resource IDs in Accounts and AVD host pool resource IDs in HostPools. Use full ARM IDs from Azure, without a trailing slash. Select **Save draft**, **Scan now**, then **Refresh** after the work loop completes. The console refreshes on demand. If the VM identity cannot read a selected scope, check event 4400.

Choose Pools from **Inventory**. Enter the verified mapping of each participating volume in Paths. One entry has the following format.

```text
/subscriptions/<subscription-id>/resourceGroups/<group>/providers/Microsoft.NetApp/netAppAccounts/<account>/capacityPools/<pool>/volumes/<volume> | \\server.contoso.com\share | 1000 | 600
```

The last two fields are optional overrides for total and concurrent profiles. Leave either field empty to inherit it. The share must match the Azure volume creation token. Initial path order follows the supplied rows while history is incomplete. Unmapped volumes remain outside the order. Add non-profile volume IDs to ExcludedVolumeIds. Their quota and throughput remain in pool accounting.

In Computers, use actual domain machine principals, for example **CONTOSO\AVD01$**. Short names must match AVD inventory and be unique across the configured host pools. Domain-joined hosts are required for this authenticated pilot. Keep the customer’s initial FSLogix configuration in the image or baseline. Test full desktops and published apps separately. Existing per-user overrides stay untouched.

**Discovery lasts 24 hours.** Saving a changed plan withdraws acceptance. The service remains in monitoring mode after discovery until you accept the new configuration. Choose End discovery early only if you want to finish observation ahead of time. Accept / resume authorizes the saved revision. Pause suspends delivery while preserving last applied values. A scan reads inventory and computes proposals. The Test event button writes Application event 1002.

## Interpret the recommendations

The service scans on startup, after local commands and approximately five minutes after each completed scan. It inventories SID-based directories one level below each configured share root. VHD and VHDX files are counted once per user per volume. AVD sessions mapped to directory SIDs provide an estimate of concurrent attachment. A missing identity mapping makes concurrency unknown. Current concurrency history accumulates in memory. After restart the Azure history is queried again. Profile counts from scans are estimates and may miss custom layouts.

Standard starts at 28 days, 10 percentage points, three daily observations and a seven-day hold. Conservative and Responsive change those values. Choose Customize for explicit thresholds. Peak and percentile are based on sampled data. An offline share or unavailable metric holds a new order. Confirm unusual recommendations against FSLogix and ANF before acting.

The controller requests commercial Azure metrics and optional USD consumption rates using the pool region only. [Pricing settings and failure handling](Storage.md#pricing-and-outage-behavior) explain StorageCosts verification and direct Azure mode. Preview figures compare base provisioned capacity and Flexible throughput above 128 MiB/s. They exclude negotiated rates, real transfer patterns, cooling and the feasibility of individual changes. An estimate is never an authorization to spend. Current estimates use the allocated volume commitments. The execution settings have independent absolute limits. Keep EnableStorageWrites off while validating the recommendations.

## Deliver the shared list

1. Inspect the order. Confirm existing roots are retained. Choose Placement → Automatic only on the pilot group, save, wait for a successful scan and accept the plan. Select **Export host.json** after verifying the endpoint and scope. The exported public key is pinned. The generated allowlist includes approved SMB servers. Restrict it to exact UNC roots when necessary. A different server, certificate key or scope requires a fresh package.
2. Protect the package directory and JSON against modification. Put the signed helper, Install-Host.ps1 and host.json together. Test the host installation in elevated 64-bit Windows PowerShell. The helper runs as SYSTEM at startup and every 15 minutes with a randomized first run. It never runs synchronously in the sign-in path.
3. For Group Policy, stage the three files together in an admin-write, computer-read location and add the signed installer as a startup script to a **dedicated pilot computer GPO**. Use Export-Policy.ps1 with PilotGpo to back up the configured object for GPMC import. Import into a separate object and verify script paths before linking. A reference to an external share stays external.
4. For Intune, pass the approved Microsoft IntuneWinAppUtil path to Export-Policy.ps1. Upload the resulting Win32 package, assign to pilot devices under SYSTEM and use the 64-bit PowerShell host. Detect the scheduled task and installed version. Avoid applying both delivery methods to the same computer.
5. Run Test-Policy.ps1 with the expected paths in order. Check **Overview** for a readback from the actual machine identity and run a synthetic sign-in. Changing policy content on an already trusted server needs no helper update. The helper refuses to drop an existing root. Handle root retirement separately with customer review.

```powershell
.\Export-Policy.ps1 -HostJson .\host.json -OutputDirectory C:\Pilot\Policy -PilotGpo 'ANF Sync Pilot' -IntuneWinAppUtil C:\Tools\IntuneWinAppUtil.exe
.\Test-Policy.ps1 -Expected '\\server.contoso.com\profilesB','\\server.contoso.com\profilesA'
```

When the endpoint, certificate or validation fails, the task preserves the machine's working list. No fallback list is bundled. If no initial value exists and the service cannot be reached, initial placement is unavailable. An actual SMB outage can still prevent a profile attachment. A green sync result does not guarantee a working mount.

## Stop and recover

Pause publication before changing controller identity, database or certificate. Use the customer's existing package deployment process to replace a signed helper. Check the next successful report and the registry. To remove the task, run Install-Host.ps1 with the Uninstall switch. This preserves FSLogix registry settings. Stop the service before backing up its local database. Restore state and reconcile current host revisions before re-enabling publication. Never force older settings by deleting anti-rollback state. Test account changes and certificate rotation in a pilot group before rollout.

## Diagnose inventory and delivery

Click Refresh and then Export diagnostics for counts, the last inventory time, policy revision, active event IDs and the latest 50 event timestamps and IDs. Review the export before sharing. It omits network paths, host and user names, account identifiers, resource IDs, certificate data and free-text log messages.

The controller checks for the same profile SID on multiple roots, unexpected virtual disk folder names and active sessions with no recognized profiles. These observations suspend delivery. Existing host settings remain in use. Investigate all copies before any manual action. The service cannot choose the correct copy, merge changes, or detect every unsupported layout. An isolated host sync warning leaves the endpoint available for the next retry.
