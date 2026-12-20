# Pilot and acceptance record

Record the controller and policy revisions, tested OS and FSLogix versions, network mode and ANF service level. Use synthetic users, two disposable session hosts, two isolated SMB volumes and both desktop and RemoteApp application groups. Do not use real user profiles for fault tests.

## Check the data path

1. Verify share permissions under the actual user and controller identities. Run the controller as a service and sign out the operator. Confirm the service still sees the shares after a reboot.
2. Begin read-only discovery. Compare the list of AVD hosts and every pool, volume and share with the portal. Verify the console reports missing evidence and no published order is served. End discovery without accepting. Confirm the result stays read-only.
3. Pilot the task on one test computer. Confirm the actual registry entry using Test-Policy.ps1 and inspect the controller's last observed version. Compare a folder created during test user A's first sign-in against the actual VHDX attached according to the session-host FSLogix profile log. Save a marker, sign out and reverse the order of the same paths. Repeat on a different host. The marker and original VHDX must be present. Test user B's first sign-in independently.
4. Repeat under RemoteApp. [Desktop shell protections can be bypassed by published applications](https://learn.microsoft.com/en-us/fslogix/troubleshooting-old-temp-local-profiles). Verify where writes land. Treat any unexpected local, temporary or duplicate profile as a failed layout. Do not enable automatic publication for an unverified layout.
5. Test old policy versions, a damaged signed document, different roots, user-specific settings, a blocked endpoint and a machine with no prior registry value. Confirm no controller dependency at sign-in and no loss of existing paths. The original golden image provides the fallback. Test removal and replacement of the helper while the controller is unavailable.

## Prove failure visibility

| Fixture | Expected evidence |
| --- | --- |
| An online AVD machine never runs the task | 4201 after grace |
| An enrolled machine stops reporting | 4202 after grace |
| Apply reports success while readback differs | 4203 |
| Old helper reports an earlier order | 4204 after grace |
| Another policy changes the same revision hourly | 4205 after two corrections within six hours |
| Profiles disabled, Cloud Cache present or FSLogix service stopped | 4206, 4207 or 4208 with no registry write |
| Only lower roots gain profiles in three fresh observations after grace | 4209, investigate first-root access |
| A virtual disk in an unrecognized folder, duplicate SID on two roots or no recognized profiles with sessions | 4314, 4315 or 4316, preserve all data and suspend delivery |
| AVD inventory fails while an incident is active | 4400 and no false recovery |
| A good receipt arrives after repair | 5100 referencing the original incident |
| Controller or monitoring agent stopped | Independent missing-signal alert in Azure Monitor |

Confirm warnings never drain hosts, change storage ACLs or disconnect users. Check Event Viewer and query Log Analytics independently. Measure discovery duration and query latency at realistic scale. Record any interval in which an actual failure occurred between probes.

## Acceptance work still needed for storage operations

Use Test-ProfilePair.ps1 on two offline lab folders to compare their files, primary stream hashes, security descriptors and source stability. It refuses ambiguous evidence. It does not prove exclusive access, application consistency or authorization to delete the original.

Test sign-in during staging, a brief reconnect between scans, interrupted rename, stale host searches, changed ACLs and a stopped controller in a protected window. Require exactly one authoritative writable copy, no lost writes and no restrictions left behind. Verify recovery by restoring an offline synthetic profile from a real batch snapshot.

Replay allocation calculations against live Manual QoS API data, especially Premium and Ultra with cool access. Validate fixed limits, paid overlap, in-place changes, Flexible cooldowns and safe cleanup of controller-owned empty pools. Treat the current preview as an estimate. The storage workers are compiled and disabled by default. Their real SMB and Azure behavior still requires this pilot. Start with [one controlled operation at a time](Storage.md).

Check that Flexible plans show only the existing pool. Verify a capacity-only update leaves throughput unchanged and a throughput-only update leaves capacity unchanged. Test transfers only among Standard, Premium and Ultra pools.
