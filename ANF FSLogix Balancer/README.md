# ANF FSLogix Balancer

[![Download signed pilot EXE for Windows x64](images/download-pilot.svg)](https://github.com/tvanroo/public-anf-toolbox/releases/download/anf-fslogix-balancer-v1.3.1-pilot/AnfBalancer.exe)

**Windows x64 · Pilot prerelease · For isolated testing only**

[Release notes](https://github.com/tvanroo/public-anf-toolbox/releases/tag/anf-fslogix-balancer-v1.3.1-pilot) · [SHA-256 checksum](https://github.com/tvanroo/public-anf-toolbox/releases/download/anf-fslogix-balancer-v1.3.1-pilot/AnfBalancer.exe.sha256) · [Tagged source](https://github.com/tvanroo/public-anf-toolbox/tree/anf-fslogix-balancer-v1.3.1-pilot/ANF%20FSLogix%20Balancer)

Manage the order in which FSLogix searches SMB shares, move offline profiles away from a retiring share, and plan Azure NetApp Files capacity and throughput changes. One domain-joined Azure VM runs the controller. Administrators use the local Windows console. Session hosts receive the approved order through a signed helper.

[Illustrated product guide](https://www.vanroojen.com/products/anf-fslogix-balancer.html) · [Installation](#install-and-check-discovery) · [Host delivery](#verify-host-delivery) · [Migration](#empty-a-share) · [Troubleshooting](#troubleshooting) · [Report an issue](#request-support)

> [!IMPORTANT]
> Use disposable profiles and isolated storage for evaluation. This is an independent pilot. Microsoft and NetApp do not endorse or support it. The controller includes real write operations. Keep discovery locked for your first assessment. `v1.3.1-pilot` has passed live Azure lab validation through discovery, HTTPS/Kerberos host delivery (`1110`, `4214`, `1100`, `1101`), Azure Monitor Event `1002` ingestion, ANF batch snapshot creation (`1305`), atomic protected profile switches (`1306`, `1301`), and service restart durability.
>
> **Sign-in protection guardrail:** Do **not** block direct RDP by setting `fDenyTSConnections = 1`, which breaks AVD's `SxSStackListenerCheck` and marks the session host `Unavailable` (Event `4210`). Combine `AllowNewSession = false` with an **NSG rule or Windows Firewall (`netsh advfirewall firewall`) inbound TCP `3389` block** instead. Also ensure your AD domain controller starts before the controller VM (or allow TCP `8443` scoped to session-host IPs across profiles) if NLA falls back to `Public` on reboot.

![Example migration plan with a source and proposed destination](images/overview.png)

*Illustrative inventory from the console with synthetic paths. No customer telemetry.*

## Choose your task

| Goal | Start here | What changes |
| --- | --- | --- |
| Find crowded volumes | **Inventory** → **Scan now** | Refreshes evidence. No profile copy. |
| Favor a less busy share | **Set rules** → **Publish the location order** | After approval, participating hosts can receive a new search order. |
| Empty an SMB share | **Choose locations** | A migration draft demotes selected sources and defines completion behavior. |
| Adjust headroom | **Advanced settings** → **Scaling** | Separate capacity and throughput policies can resize resources and change the bill. |
| Audit behavior | **Monitoring** → **Read events** | Reads local controller events. Azure deployment is a separate action. |

## Architecture and permissions

```mermaid
flowchart LR
  A[Local Windows console] -->|Named pipe| B[Controller service]
  B -->|VM identity| C[Azure inventory and AVD sessions]
  B -->|Domain account over SMB| D[Profile shares]
  E[Group Policy or Intune] -->|Deploy helper| F[Session host]
  F -->|Fetch signed order and report actual order| B
  F -->|Local registry| G[FSLogix VHDLocations]
  B --> H[Windows Application log]
  H -. optional collection .-> I[Azure Monitor]
```

| Identity | Access for the pilot | Keep separate |
| --- | --- | --- |
| Local operator | Administrator on the controller. Sign in to Microsoft when a reviewed Azure action needs more access. | The service continues after you sign out. |
| Controller VM | System-assigned identity with Reader on the relevant discovery group or scoped ANF resources, VM and NIC. Include host pool and session read access. | Azure resource access does not grant access to files. |
| Windows service | Dedicated domain account such as `CONTOSO\svc-fslogix` or an authorized gMSA such as `CONTOSO\svc-fsl$`. Allow service logon, SMB traversal, listing and metadata reads. | For balancing, validate data, security descriptor, staging, rename and cleanup rights. Review the scope of ANF administrator access before granting it. |
| Session host | Approved computer account such as `CONTOSO\AVD01$`. DNS and a private HTTPS route to the controller on port 8443. | Existing policy or image provides the initial list. |
| Azure deployment operator | Permission to deploy the specific monitoring resources and query the workspace. | Monitoring, role assignment and storage write privileges are separate decisions. |

## Install and check discovery

1. Use a dedicated, domain-joined Azure Windows VM with a desktop, working domain DNS and time synchronization. Check SMB connectivity to each share on TCP 445 and Azure API access. Review Accelerated Networking before timing transfers.
2. Download the pilot EXE above. Compare its SHA-256 with the release checksum and verify the publisher and signature before launch. Stop if the signature or expected publisher differs.

   ```powershell
   Get-FileHash -Algorithm SHA256 -LiteralPath .\AnfBalancer.exe
   $sig = Get-AuthenticodeSignature -LiteralPath .\AnfBalancer.exe
   $sig.Status
   $sig.SignerCertificate.Subject
   ```

   Expect `Valid` and **vanRoojen LLC**. Launch **AnfBalancer.exe**. The guided release embeds its installation script.
3. Review domain trust and managed identity. **Sign in & repair** previews missing access before applying it. Recheck after propagation. Use the Windows credential prompt for a regular service account.
4. Under **Setup**, find the capacity pools and AVD host pools. Search additional resource groups if necessary. Confirm the full resource IDs and SMB roots. Clear unrelated paths before saving. Replacing the discovery draft resets custom rules.
5. Select **Check access**, then **Inventory**. Compare counts to known profile folders, throughput and quota to ANF, and sessions to AVD. An empty result from a failed query is unknown. Verify a real profile is visible on a populated share.
6. Keep the 24-hour observation period. A plan still needs acceptance after the timer ends. The local discovery lock independently prevents live publication and storage execution. Preparing HTTPS or deploying monitoring can make changes even during discovery.

## How placement works

The score is the largest ratio below, multiplied by 100. A value of 100 means at least one target has been reached. It can exceed 100.

- Used capacity divided by volume quota.
- Profile count divided by the per-volume target.
- Selected percentile of daily peak throughput divided by allocated throughput.
- When available, the selected percentile of concurrent profiles divided by the concurrency target.

For example, two volumes each use 50% of their quota. With a target of 1,000 profiles, a volume holding 900 profiles scores at least 90. A volume holding 300 can score 50 if no other constraint is higher. The second volume can be preferred even though both have the same free percentage.

| Sensitivity | History | Minimum gap | Consecutive daily reviews | Hold after a change |
| --- | ---: | ---: | ---: | ---: |
| Conservative | 42 days | 15 points | 5 | 14 days |
| Standard | 28 days | 10 points | 3 | 7 days |
| Responsive | 14 days | 5 points | 2 | 3 days |

The timing rules stabilize changes to an existing order. Incomplete evidence holds back changes. Missing inventory alone cannot retire a location. A published order affects subsequent searches. Moving an existing profile requires separate permissions and protection.

## Verify host delivery

1. Open **Host delivery**. Confirm the approved computers. Prepare HTTPS with a matching certificate and check the Kerberos service name. Confirm ownership before registering a missing name. Certificate setup can restart the service.
2. Export an **audit kit**. For Group Policy, deploy the generated `Host\Startup.cmd` with its dependencies as a computer startup script. For Intune, use **Package for Intune** and the generated detection and install instructions. The administrator controls assignment.
3. On the pilot host, use the exported `Test-Deployment.ps1 -RunNow` in elevated Windows PowerShell. Check the computer, timestamp, deployment and ordered paths reported under **Verify host reports**. Compare with this read-only command on that same host.

   ```powershell
   Get-ItemPropertyValue -LiteralPath 'HKLM:\SOFTWARE\FSLogix\Profiles' -Name VHDLocations
   ```

4. Audit mode reads the existing value. Live mode requires an approved publication and a live helper. The helper runs on the session host, retrieves the signed list and reports the local result. If the controller is unreachable, the host keeps its last list. Avoid another policy continually rewriting the value.
5. Use an isolated test identity. Verify attachment and persistence across sign-out and sign-in. Test a full desktop and RemoteApp separately. An application opening does not establish that the expected container mounted.

![Computer approvals, certificate configuration and policy export with example data](images/delivery.png)

## Empty a share

1. **Choose locations** → **Read host locations**. Select the paths to empty. Register a trusted SMB root manually only when necessary. Check source permissions even for a share outside ANF.
2. Preview the inventory. Keep a verified destination with free space, profile slots and throughput headroom. Selected sources move to the end of the search list so existing profiles remain discoverable.
3. Choose whether to retain the empty paths for review, remove them and stop, or remove them and continue balancing. Save the draft. Review the folders and permissions under **Check access**.
4. Under **Set rules**, choose protected windows or opportunistic work, batch size, retention and optional snapshots. The default removal policy can delete verified originals. For the first pilot, keep originals for review and test recovery. Batch snapshots default to off and use seven days of retention when enabled. Confirm independent protection for external sources.
5. Drain the affected hosts and protect direct RDP and every other sign-in route. A disconnected session can still hold a container open. Never attest to protection based solely on the AVD session count.
6. Review the exact saved order, storage flags and original retention before activation. **Track progress** shows remaining profiles and activity. Confirm the destination attachment using a test account before increasing the batch size.

A staged copy is private until the protected switch. Reuse of the source invalidates the staged data. Do not assume a rename across two shares is atomic. Source removal from the order requires two protected empty scans and no retained originals blocking completion. Removing a path does not delete the share.

![Example of a scheduled copy window with storage writes disabled](images/rules.png)

## Capacity, throughput and cost

Begin with recommendations. Set absolute ceilings for volume size, volume throughput, pool size, aggregate capacity and pool count before allowing growth. Keep other scaling runbooks away from managed resources.

- Manual QoS permits separate quota and throughput decisions within the available pool budget. Review the current allocatable throughput for cool-access pools.
- Flexible capacity and throughput are adjusted in place. Pool optimization considers eligible Standard, Premium and Ultra destinations. Flexible is outside that move set.
- Compare regional estimates against your actual agreement. Exclude unsuitable tiers. Review any overlap cost before allowing creation ahead of retirement approval. Excluded volumes still consume pool resources.
- Pause before investigating an unexpected change. Verify Azure provisioning state, the current resource ID, actual allocation and pending approvals before retrying. Pausing does not undo completed changes.

## Monitoring and recovery

**Monitoring** → **Read events** reads the Windows Application log. For Azure collection, choose the destination workspace and agent, then export a template or review deployment. Collection, workbooks and alerts can incur charges. Event 1002 carries a unique test identifier. Wait for ingestion and use **Check again** to query that same event. A deployment success alone does not prove collection.

```powershell
Get-WinEvent -FilterHashtable @{
    LogName = 'Application'
    ProviderName = 'ANF.FSLogixBalancer'
    StartTime = (Get-Date).AddHours(-2)
} -MaxEvents 30 | Select-Object TimeCreated, Id, LevelDisplayName, Message
```

## Troubleshooting

| Symptom | First checks | Safe response |
| --- | --- | --- |
| Console cannot reach the service | Check `Get-Service AnfBalancer`, local elevation, service logon and System events. | Reconnect and check the saved revision before repeating a request. |
| Missing pools or zero profiles | Check subscription, group, identity propagation, SMB DNS and the service account’s directory rights. | Compare known folders. Keep writes disabled until counts match. |
| Host stale or mismatched | Check the assigned kit, computer account, private DNS, HTTPS certificate, Kerberos name and actual registry order. | Repeat an audit on one host. Hold switches until receipts agree. |
| Profile skipped or locked | Check disconnected sessions, other access routes and open handles. | Wait for normal sign-out. Never force a container closed. |
| Two copies or unexpected temporary profile | Check the exact SID, paths and host logs. | Pause. Preserve both versions and changes. Investigate under controlled access before choosing a recovery copy. |
| No Azure test result | Check the local event, agent, rule association, workspace, query rights and ingestion delay. | Recheck the same marker before redeploying. |
| A switch was interrupted | Review controller events and both private and published locations. | Keep access protected. Preserve source, destination and journal. Do not manually rename or delete staged files. |

## Inspect and build the source

[Controller and console](Controller/) · [Decision logic](Core/) · [Session host helper](Host/) · [Deployment scripts](deploy/) · [Monitoring templates](monitor/) · [Tests](Tests/)

Use the .NET 10 SDK from this directory. The console and helper target Windows. The synthetic tests can also run on macOS or Linux.

```sh
dotnet build Balancer.slnx -c Release
dotnet run --project Tests -c Release --no-build
```

A development build exercises the code. For the guided Windows pilot, download the signed release above. [Build.ps1](deploy/Build.ps1) describes Windows packaging and signing with SignTool. The public source excludes signing credentials and private lab infrastructure. The pilot EXE was signed before the source was imported into this public tag. Its embedded commit identifier reflects the earlier development checkout.

For rollout testing, see the [console walkthrough](docs/Workflow.md), [host and monitoring guide](docs/Connections.md), [migration safeguards](docs/Drain.md), [storage and recovery notes](docs/Storage.md) and [two-host validation checklist](docs/Pilot.md). Standalone PowerShell deployment examples assume a separate build output folder. The pilot EXE embeds the guided installer and host export tools.

## Request support

[Open a GitHub issue](https://github.com/tvanroo/public-anf-toolbox/issues/new?template=fslogix-balancer.yml) with **[FSLogix Balancer]** in the title. Include build, Windows and FSLogix versions, operating mode, last successful step, expected and actual results, UTC time, event IDs and sanitized reproduction steps. State whether any profiles or Azure resources changed.

**Public issue reports are visible to others.** Review exported diagnostics locally. Remove usernames, SIDs, tenant and subscription IDs, share names, hostnames and sensitive paths. Never attach credentials, tokens, private keys, raw profile data or an unreviewed diagnostics export. Use a private reporting channel for security concerns.
