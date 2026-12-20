# Drain one or more FSLogix locations

## Start with an analysis

1. On the controller open the installed AnfBalancer.exe as administrator. Choose **Migration → Select sources & preview**.
2. Choose **Refresh locations** after the signed helper checks in. The controller reads the approved hosts' latest reports. In **SMB sources**, inspect host coverage or enter a trusted UNC path manually. A host report alone never causes the controller to open a share.
3. Check one or more source locations and choose **Analyze / progress**. Confirm the server names. The service enumerates the selected roots, counts SID-named profile folders with a single VHD or VHDX, and previews the order. This step does not save a plan, edit ACLs, publish policy or move data. Folder counts use file lengths. Review unusual layouts separately.
4. Keep at least one mapped ANF destination. Every remaining mapped eligible location is a candidate. Active locations retain their relative priority. Selected locations stay searchable at the end. Hosts using an old list can still create new profiles there.
5. **Save migration draft** stores the selection and turns storage writes and balancing off. Initial drain drafts retain originals for seven days. Choose another retention policy before activation if needed.

## Prepare for an authorized switch

- **Enable production controls** is a separate, confirmed operation on a discovery installation. It restarts the controller with its existing HTTPS configuration and preserves the discovery deadline. It exposes approval and write settings. The administrator still needs to save and accept a plan.
- Review the active and draining paths, SMB identity, and permissions. Use **Prepare private folders** after saving the draft to create missing private .anf-balancer directories. This writes to all listed roots. Existing permissions are preserved. Verify ordinary users cannot reach staged data. Do not use a permissive lab ACL in production.
- In **Balancing plan** set Location order to Automatic. Confirm all AVD host pools and approved computers. Set the schedule, batch size, throughput cap and original retention. Choose explicit protection for external shares. Automatic source snapshots require a mapped ANF volume. Use a small initial batch.
- Enable BalanceProfiles and EnableStorageWrites only after reviewing the switches. Set ExternalProtectionConfirmed only when admission is protected across AVD, direct RDP and other access routes. The controller checks all selected session hosts for AVD drain mode and zero AVD sessions. It does not enforce the admission block. Direct RDP can be invisible to the AVD API.
- Save the draft, scan and review. Choose **Accept / resume**. Wait for the discovery deadline or use **End discovery early** deliberately. Recheck the published order. While a drain is configured, other automatic storage optimizations wait behind it.
- Export and assign a fresh live kit from **Group Policy and Intune**. On a single lab host run the exported Host folder's signed Install-Host.ps1 elevated and then Test-Deployment.ps1 -RunNow. Only a live helper can apply policy. The pilot helper only reports. Confirm every approved host is online and returns the current signed revision. Existing unlisted search paths block application.
- Use **Analyze / progress** for a fresh count and journal summary. Check the Application event source ANF.FSLogixBalancer for events 1112, 1113, 1114, 1300–1308, 1311, 1312, 4216 and 4600. Busy files are deferred. Duplicate or ambiguous evidence can stop the batch. A verified switch consists of two renames and needs continuous protection.
- **Pause controller** pauses all automation at a safe boundary. Resume from the main console. **Clear draft** does not reverse completed switches or delete host paths. Resolve outstanding copies and original retention first. An empty source stays searchable by default.

## Choose what happens after migration

Select a completion action before saving the source list. Holding for review preserves the previous behavior. Removing cleared paths either freezes the final search order and stops storage writes or continues profile balancing on the remaining locations. Both automatic choices turn off automated Azure scaling and pool changes. To restart ranking after a one-time migration, clear the final order hold in **Balancing plan**, save and accept the new revision.

Keep direct sign-ins blocked and AVD drained through final confirmation. Two protected scans at least a minute apart must see all sources empty, including private holding folders. Pending copies, snapshots, retained originals, unexpected files and missing host evidence delay removal. The initial seven-day retention can delay completion by seven days. The controller records event 1115 on the first empty scan and 1116 when it commits the signed order. No share or volume is deleted.

Update all host helpers before testing. A live helper checks the exact prior order before dropping paths. Older helpers and hosts with unexpected local paths can refuse the update. Event 1116 confirms the controller decision only. In **Activity**, verify every host reports the final revision before restoring access. If a host differs, preserve its registry value and investigate the extra paths and competing policies before retrying.
