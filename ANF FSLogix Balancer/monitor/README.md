# Operational checks

Use the Application log on the management VM, provider **ANF.FSLogixBalancer**. The service compares the AVD inventory, operator-approved computer accounts and most recent authenticated registry readbacks. A download alone never counts as a successful application. The helper sends a revision, result and SHA-256 digest of ordered, case-normalized paths. The service records receipt time on its own clock. Receipts are machine assertions, not proof that a profile has attached.

| ID | Meaning and response |
| --- | --- |
| 1000, 1001, 1002, 1100 | Controller heartbeat, local operator action, test event, publication |
| 1200, 1201 | Azure operation submitted and confirmed. A submission without confirmation requires a readback. |
| 1300, 1301 | Verified private stage and successfully published profile. |
| 1302, 1303 | Stale stage cleared and original cleanup completed. |
| 3100 | Volume reached a planning target. Check the limiting measure in the console. |
| 4201 | No receipt after the grace period. Check enrollment, DNS, certificate, machine identity and task. |
| 4202 | Stale or invalid observation time. Check the last successful task and controller time. |
| 4203 | Rejected policy or failed readback. Review the local ANFProfileSync event and prior paths. |
| 4204 | Revision or actual ordered digest differs after the grace period. |
| 4205 | Two repairs on one revision less than six hours apart, even with successful checks in between. The initial application is excluded. Look for another policy writing VHDLocations. |
| 4206–4208 | Profiles disabled, Cloud Cache present, or FSLogix service not running. |
| 4209 | Three successive growth observations on lower-priority roots only, after grace. Check actual application, user overrides, share availability and permissions. Counts cannot attribute an individual sign-in. |
| 4210–4213 | AVD status issue, no inventory, missing expected host, or unapproved host. |
| 4301–4306 | Incomplete concurrency, pool allocation disagreement, SMB or metric failure, missing volume, cool access caveat, expiring certificate. |
| 4310–4313 | Unclassified volume, acceleration disabled, network evidence unavailable, retail price lookup unavailable. |
| 4314–4316 | Unclassified virtual disks, repeated identity across roots or live sessions with empty storage inventory. Check scope and layout. Preserve all copies. Publication is held. |
| 4317 | StorageCosts card missing, invalid, expired or unreachable. Check the public region URL and service clock. Direct Azure pricing is used for estimates when available. |
| 4318 | Azure verification unavailable or rates disagree. Check all five meters and the source observation time. Cost-driven transfers and creation remain on hold. |
| 4400–4404 | Inventory failure, listener failure, unavailable signing key, root removal held, publication failure. |
| 4500 | Work loop stopped. Check service recovery and permissions. |
| 4600 | Storage execution held. Check the service identity, control limits and private journal. Preserve any ambiguous copies. |
| 4601 | Outstanding Azure mutation. New execution waits for readback. Check Azure Activity Log and actual resource UUIDs. |
| 5100 | A prior issue cleared. The event identifies its original ID. |

The default task interval is 15 minutes. The controller allows 45 minutes for a new or stale receipt and evaluates after each scan. A specific helper error can appear sooner. Offline hosts retain unresolved incidents until a valid check. Use the latest heartbeat to distinguish no eligible machines from healthy coverage. Failed or incomplete inventory suspends delivery until a successful check matches the current signed publication. A paused controller leaves receipts unresolved. The heartbeat reports DeliveryReady separately from Verified. Missing monitoring evidence never means the user's desktop failed.

## Azure Monitor

Deploy [controller.json](controller.json) in the resource group of the pilot VM. Supply vmName, vmRegion, workspaceId and workspaceRegion. Set a unique prefix for each controller. Select installAgent only when the VM needs Azure Monitor Agent. Disable collectEvents when an existing rule already collects this source. Avoid double ingestion. No session host rule is installed by this template.

1. Deploy collection first. Generate a test event from the console. Check the Event table for source ANF.FSLogixBalancer, event 1002 and the expected VM resource ID. Check RenderedDescription includes the heartbeat counters.
2. Confirm Heartbeat rows from Azure Monitor Agent and controller event 1000 separately. Add actionGroupIds and enableAlerts. Validate event delivery and a 30-minute silent interval in a test workspace. Scheduled alerts evaluate every five minutes. Standard Azure monitoring charges may apply.
3. Use [Status.kql](Status.kql) for incident investigation within the selected time range. Check the console for incidents older than that range. Neither a stopped service nor a stopped agent can reliably alert about itself.

## RemoteApp

The optional [RemoteApp query](RemoteApp.kql) uses AVD WVDConnections records and [FSLogix host events](https://learn.microsoft.com/en-us/fslogix/troubleshooting-events-logs-diagnostics). On a pilot host, enumerate the actual channels with Get-WinEvent -ListLog *FSLogix*. Adjust the sample names to the deployed version. Collect selected Apps Admin and Operational warnings and errors using the customer's Windows events rule and agent on those hosts. Configure AVD diagnostic logs to the same workspace and validate the FQDN format on both sides.

The query identifies possible matches within three minutes. Do not identify an individual using the shared host and time alone. Use FSLogix Profile logs on the host to verify the attachment and ask affected users to save work to persistent storage before sign-out. Route only the minimum incident detail necessary. This sample is for English event messages. Test filters on the exact image before relying on them.

## Guided setup and audit

Use [Monitoring and deployment](../docs/Connections.md) to prepare a VM-specific ARM deployment, workbook and alerts. The source filter remains ANF.FSLogixBalancer in Application. Keep the resource before the first vertical bar for compatibility. Setup and decision events add human-readable details followed by scope, plan version and correlation.

| IDs | Evidence |
| --- | --- |
| 1005 | Operator and changed setting with previous and new values |
| 1010–1011, 1020 | Controller lifecycle and discovery upgrade |
| 1012–1019 | Monitoring, ingestion checks, HTTPS preparation and package exports |
| 1101, 1110 | Live host observations and authenticated read-only pilot results |
| 1102–1107 | Measured volume pressure, scaling suggestions, order rationale, balance proposals, delivery readiness and discarded scans |
| 1200–1203 | Submission, Azure readback, storage permissions and reasons for holding work |
| 1300–1308 | Balance copy, verification, cleanup, snapshot protection, switch and recovery |
| 4101–4102, 4214 | Rejected console request, setup error and pilot mismatch |

Repeated unchanged findings are summarized by heartbeat and incident transitions. Event 5100 applies to reconciled incidents. For a failed pilot check, confirm a later 1110 for the same machine and deployment. A missing heartbeat needs independent monitoring. The controller DCR does not collect host Application logs.
