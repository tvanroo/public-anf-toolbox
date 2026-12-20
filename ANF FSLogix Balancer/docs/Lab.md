# First run | Discovery lab

Use a clean domain-joined Windows Server Azure VM with Desktop Experience and private connectivity to AD and ANF. This lab edition installs a 24/7 service with an enforced discovery lock. No certificate, incoming port, host agent, policy or API key is required. The guided release offers an in-place upgrade from the original discovery pilot. See [Monitoring and deployment](Connections.md). The existing full HTTPS install procedure is separate.

## Prepare once

1. Start AnfBalancer.exe. Approve elevation. The first run checks domain trust and the VM identity. If needed, select **Sign in & repair** to approve enabling the identity and then the missing Reader access. Each change requires a separate review. Allow time for Azure permission changes.
2. The default search uses the VM resource group. When storage or session hosts live elsewhere, the VM identity also needs read access there. Use the resource group search to add each group.
3. The signed installer grants the dedicated account Log on as a service locally. Check domain policy for overrides. Check for conflicting deny rules. For a gMSA authorize the VM to retrieve its password and install the gMSA. Grant only SMB list, traverse and read attributes on the roots and immediate profile directories. Avoid ANF Administrators membership for discovery. Test with known lab profiles to detect hidden folders.
4. Provide AD DNS, TCP 445 to ANF, direct IMDS access and HTTPS to management.azure.com, storagecosts.cloud and prices.azure.com. Check Accelerated Networking on the controller NIC. Record the existing VHDLocations on representative hosts.

## Run the wizard

1. Confirm the publisher is vanRoojen LLC. The EXE contains the signed installation script.
2. Enter DOMAIN\svc-fslogix or DOMAIN\svc-fsl$ and select **Review installation**. Use only the Windows credential prompt for a standard account. The wizard checks the signed files, VM identity token, domain trust and account resolution. It tests gMSA retrieval when the AD cmdlet is available. The service start tests effective logon. It does not change AD policy. If setup partially fails, inspect Services and System events before retrying. Preserve existing ProgramData and Program Files directories.
3. The wizard starts with the controller resource group. If discovery is empty or access is denied, enter the lab resource group name and select **Find resources**. Subscription-wide list permission is unnecessary for a group search. For separate resource groups, search each in turn. Results accumulate. Check the full IDs and choose capacity pools above and AVD host pools below. Choose only hosts sharing the same profile roots.
4. **Find SMB paths** reads session hosts, user sessions, pool properties and volume inventory. This reads metadata via managed identity. It does not prove SMB access. Confirm each suggested path against ANF mount instructions. Edit missing paths using the actual UNC root. Clear paths for unrelated volumes. A single unambiguous SMB FQDN plus creation token is required for automatic suggestions. No guessed DNS aliases. Exclusions remain part of pool accounting.
5. **Review discovery draft** starts the service scan under the configured domain identity. Select **Refresh** after the scan. To rerun use **Setup**. Replacing a draft resets custom settings after confirmation. To keep custom settings use **Advanced settings**.

## Pass criteria

- **Overview** shows Discovery locked with profile copies off. The 24 hours start at first service initialization. After that expect Monitoring only. Local installations cannot accept a plan, publish policy or perform storage operations.
- **Inventory** has a performance row for every included UNC. Compare profile counts to known SID folders containing a VHD or VHDX, AVD sessions to Azure, and volume quotas, usage and throughput to ANF. Check pricing on an eligible Manual QoS pool. A zero count on a populated share is a failure. **Monitoring → Export diagnostics** should show VerifiedVolumes equal to included volume count, DeliveryReady false and Revision null.
- **Location order** shows no publication. Existing session host VHDLocations must be unchanged. Confirm no Azure resource changes by the VM identity in Activity Log. Azure Activity Log does not audit SMB writes.
- **Activity → Send test event** emits 1002 in Application under ANF.FSLogixBalancer. Expect recurring 1000 events with DeliveryReady=False. Verified=0 refers to host receipts. No 1100, 1200 or 1201. Investigate 4303 for SMB, mapping or metrics, 4311/4312 for NIC or Reader, 4400 for discovery and 4500 for service failure. Compare actual scope with the portal even when there is no warning.
- Sign out and check that scans continue. Reboot the lab VM and verify the AnfBalancer service resumes under the same account. Record a full day of fresh scans. To stop, run Stop-Service AnfBalancer elevated. Startup remains automatic. Preserve ProgramData\AnfBalancer and Application events.

The template and checklist are unsigned. This lab package contains no host installer. A later end-to-end test of policy, logons or storage operations needs a separate HTTPS-enabled controller setup. Do not enable these by editing service.json.
