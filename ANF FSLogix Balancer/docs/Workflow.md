# FSLogix Balancer 1.3

Use the **ANF FSLogix Balancer** desktop shortcut. The title shows the controller name and build. The installed application lives in `C:\Program Files\ANF Balancer`. Older pilot directories are separate builds. Closing the console leaves the service running.

The main interface uses local content embedded in the signed executable. On first use it offers to install Microsoft Edge WebView2 if absent. The native compatibility console remains available when the runtime cannot start. The service and session hosts do not use WebView2.

## Choose your starting point

- **First installation** starts automatically when the Windows service is absent. Launch the EXE, review domain and Azure access, then enter the service account. The signed installer runs from the application. [First run](Lab.md) covers account preparation and validation.
- **Setup** finds capacity pools, AVD host pools and SMB paths. Review every path before saving. Replacing scope resets the discovery draft. Use **Advanced settings → Scope** to preserve existing rules.
- **Host delivery** checks computer identities, prepares HTTPS and checks Kerberos. Start with **Export audit kit**. Review the reported computer and deployment before assigning live policy. [Host delivery](Connections.md) covers distribution.
- **Advanced settings** groups execution permissions, resource scope, placement, scaling, profile copies and pool costs. Switch categories freely while editing. **Review changes** compares the draft to the saved settings. Saving requires separate plan approval. Pause active automation before editing.
- **Monitoring** shows Windows events, exports diagnostics and finds Azure Monitor destinations. **Review deployment** shows the resources and potential charges. **Export template** saves the configuration without deploying. A successful deployment starts a delivery test. Wait for a matching event before relying on alerts.

## Run a read-only check

1. Open **Overview**. For a saved migration the source, estimated remaining profile count and proposed first destination come from controller inventory. A destination still needs spare capacity, profile slots and performance headroom.
2. Choose **Run access checks**. The app tests the VM identity, reads configured Azure resources, and checks the running service's SMB access. The Windows domain account controls file access. Azure roles alone cannot grant it.
3. Use **Choose locations** to select a trusted source and **Preview selected shares** for an updated count. Preview does not save or move data. **Read host locations** retrieves the last host reports. Use **Inventory** to inspect each location.
4. Stop here for read-only validation. The remaining steps change the saved plan or authorize automation.

## Sign in only if needed

**Sign in & repair** reviews the exact scope before opening Microsoft sign-in. A missing system identity and missing roles are separate changes. The app checks again after each change. It requests Reader on denied resource scopes. Before any pools are selected, discovery can request Reader on the controller resource group. A group assignment covers child resources. Administrator approval is required. A denial or incomplete response stays unresolved until the read check succeeds. If only some assignments succeeded, rerun checks before retrying.

The administrator token is for the local interactive repair only. The Windows service continues to use its own VM identity. For organization deployments set ANF_BALANCER_CLIENT_ID to an approved public client application ID with a localhost redirect and delegated Azure management access. The pilot uses Azure Identity's development client by default. Tenant policies can restrict sign-in. This flow does not grant Azure storage management or domain administrator rights.

## Start and finish

- **Choose locations** saves a migration draft with storage writes off. Keep at least one destination. For ongoing balancing without a migration use **Plan balancing** from Overview.
- **Check access** verifies Azure and SMB reads. **Prepare private folders** creates missing protected folders after confirmation. A sample read cannot establish write, ownership restore or switch permissions for every file.
- **Set rules** controls publishing, copying, timing and write authorization. Direct RDP can stay connected after a user closes the remote window. Protect sign-ins and confirm users have signed out before enabling switches. Check the independent scaling settings before enabling writes.
- **Review & start** shows the order and original retention. Approving a plan permits execution when observation ends. Ending observation early starts an approved plan immediately. A scan runs asynchronously. Refresh once the inventory completes.
- **Track progress** shows remaining profiles, verification and service activity. Keep protection in place until all intended profiles are verified, pending copies are resolved, and hosts confirm the expected order. Zero profiles alone does not authorize deleting a share. Timed retention delays automatic removal. See [migration completion](Drain.md).

For an ambiguous timeout, refresh and inspect activity before retrying a change. Microsoft sign-in, Windows credentials and file selection use system prompts.
