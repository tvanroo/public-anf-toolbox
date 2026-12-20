using System.Diagnostics;
using System.ServiceProcess;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace Balancer;

sealed class Wizard : Form
{
    readonly TextBox account = new() { Width = 240, PlaceholderText = @"CONTOSO\svc-fslogix" };
    readonly TextBox group = new() { Width = 260, PlaceholderText = "Optional lab resource group" };
    readonly CheckedListBox pools = ListBoxFor("Capacity pools"), hosts = ListBoxFor("AVD host pools");
    readonly DataGridView shares = new() { Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false };
    readonly Label title = new() { Dock = DockStyle.Top, Height = 74, Padding = new Padding(12), BackColor = Color.FromArgb(15,54,72), ForeColor = Color.White };
    readonly TextBox status = new() { Dock = DockStyle.Bottom, Height = 100, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };
    readonly FlowLayoutPanel actions = new() { Dock = DockStyle.Bottom, Height = 60, Padding = new Padding(8) };
    readonly Button next = new() { AutoSize = true }, back = new() { AutoSize = true, Text = "Change selection", Visible = false };
    readonly Panel body = new() { Dock = DockStyle.Fill, Padding = new Padding(10) };
    readonly CancellationTokenSource close = new();
    readonly bool install;
    int page;
    public Options? Draft { get; private set; }
    static CheckedListBox ListBoxFor(string name) => new() { Dock = DockStyle.Fill, AccessibleName = name, CheckOnClick = true, HorizontalScrollbar = true };
    static string[] Selected(CheckedListBox box) => box.CheckedItems.Cast<string>().ToArray();
    public static bool Installed => Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\AnfBalancer") != null;

    public Wizard(bool install)
    {
        this.install = install;
        Text = "ANF FSLogix Balancer   •   Local discovery setup";
        Font = new Font("Segoe UI", 10);
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1050, 620);
        MinimumSize = new Size(750, 480);
        Controls.AddRange([body,status,actions,title]);
        actions.Controls.AddRange([install ? account : group, next, back]);
        next.Click += async (_, _) => await Step();
        back.Click += (_, _) => SelectPage();
        FormClosing += (_, _) => close.Cancel();
        if (install)
        {
            var identity = new Button { Text = "Azure identity", AutoSize = true };
            actions.Controls.Add(identity);
            identity.Click += async (_,_) => {
                try { await Connections.IdentityGuide(); }
                catch(Exception e) { status.Text=e.Message; }
            };
            title.Text = "1   Install a local discovery service\r\nNo host policy, HTTPS listener or storage changes. The service starts automatically at boot.";
            body.Controls.Add(new Label { Dock = DockStyle.Fill, Padding = new Padding(15), Text =
                "Use a domain-joined Azure VM with a system-assigned identity and Reader access to your lab.\r\n\r\n" +
                "Enter a domain user or gMSA with share read access. Setup grants Log on as a service. Domain policy can override it.\r\n" +
                "For a gMSA include the final $. A standard user receives a secure Windows password prompt.\r\n\r\n" +
                "Setup verifies domain trust, VM metadata, identity access and signed files before installation.\r\n" +
                "It installs AnfBalancer in Program Files and stores local state in ProgramData. No Azure roles or file permissions on shares are changed." });
            next.Text = "Check and install";
            status.Text = "Discovery runs for 24 hours, then monitoring continues. Activation is unavailable in this installation.";
        }
        else
        {
            shares.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Include", Width = 80 });
            shares.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Pool / volume", ReadOnly = true, Width = 260 });
            shares.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "SMB root • confirm against ANF mount instructions", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
            foreach (DataGridViewColumn c in shares.Columns) c.SortMode = DataGridViewColumnSortMode.NotSortable;
            SelectPage();
            Shown += async (_, _) => await Step();
        }
    }

    void SelectPage()
    {
        page = 0;
        title.Text = "2   Select ANF capacity pools (top) and AVD host pools (bottom)\r\nSearch the VM subscription or enter one resource group. Scans accumulate for separate lab groups.";
        body.Controls.Clear();
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, Height = 300, SplitterDistance = 150 };
        split.Panel1.Controls.Add(pools);
        split.Panel2.Controls.Add(hosts);
        body.Controls.Add(split);
        group.Visible = true;
        back.Visible = false;
        next.Text = "Find resources";
        status.Text = "Select at least one of each. Clear the group to search the VM subscription.";
    }

    async Task Step()
    {
        actions.Enabled = body.Enabled = false;
        try
        {
            if (install) { await Install(); return; }
            using var azure = new Azure();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(close.Token);
            limit.CancelAfter(TimeSpan.FromMinutes(3));
            if (page == 0)
            {
                status.Text = "Checking managed identity and listing resources…";
                var result = await azure.Discover(group.Text.Trim(), limit.Token);
                foreach (var id in result.Pools) if (!pools.Items.Contains(id)) pools.Items.Add(id);
                foreach (var id in result.Hosts) if (!hosts.Items.Contains(id)) hosts.Items.Add(id);
                status.Text = string.Join("\r\n",result.Checks) + $"\r\nFound {result.Pools.Length} pools and {result.Hosts.Length} host pools in this search. If missing, check Reader at this scope.";
                if (pools.Items.Count > 0 && hosts.Items.Count > 0)
                {
                    next.Text = "Check access and find shares";
                    page = 1;
                    back.Text = "Search another group";
                    back.Visible = true;
                }
                return;
            }
            var p = Selected(pools);
            var h = Selected(hosts);
            if (p.Length == 0 || h.Length == 0) throw new InvalidOperationException("Select at least one capacity pool and one AVD host pool.");
            if (page == 1)
            {
                status.Text = "Checking AVD host and session reads, pool access and volume inventory…";
                var volumes = await azure.Review(p,h,limit.Token);
                shares.Rows.Clear();
                foreach (var v in volumes)
                {
                    var id = v.Id.Split('/');
                    var row = shares.Rows[shares.Rows.Add(v.Root != null, id[^3] + " / " + id[^1], v.Smb ? v.Root ?? "" : "Not SMB")];
                    row.Tag = v;
                    row.Cells[1].ToolTipText = v.Id;
                    row.ReadOnly = !v.Smb;
                }
                body.Controls.Clear();
                body.Controls.Add(shares);
                title.Text = "3   Confirm profile volumes and SMB paths\r\nUncheck unrelated shares. Blank SMB roots need a verified path and an explicit check mark.";
                status.Text = "AVD and ANF reads succeeded. Unchecked volumes are excluded. Saving starts service-account SMB enumeration and metric checks. Review Overview and Inventory after Refresh.";
                next.Text = "Save read-only draft and scan";
                back.Text = "Change selection";
                group.Visible = false;
                page = 2;
                return;
            }
            shares.EndEdit();
            Draft = LabScope.Draft(p,h,shares.Rows.Cast<DataGridViewRow>().Select(r =>
                ((ShareChoice)r.Tag!, r.Cells[0].Value is true ? r.Cells[2].Value?.ToString()?.Trim() ?? "" : null)));
            DialogResult = DialogResult.OK;
        }
        catch (Exception ex) when (!close.IsCancellationRequested)
        {
            status.Text = ex is OperationCanceledException ? "Request timed out. Check network access and retry." : ex.Message;
        }
        catch (Exception) when (close.IsCancellationRequested) { }
        finally { if (!IsDisposed) actions.Enabled = body.Enabled = true; }
    }

    async Task Install()
    {
        await InstallService(account.Text.Trim());
        DialogResult = DialogResult.OK;
    }
    internal static async Task InstallService(string user)
    {
        if (!Regex.IsMatch(user, @"^[a-zA-Z0-9.-]+\\[a-zA-Z0-9._-]+\$?$") ||
            user.Split('\\')[0].Equals(Environment.MachineName,StringComparison.OrdinalIgnoreCase) || user.StartsWith(@".\"))
            throw new InvalidOperationException(@"Enter DOMAIN\user or DOMAIN\gmsa$.");
        if(Installed)throw new InvalidOperationException("The service is already installed. Refresh to reconnect.");
        var dir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"ANF-Setup-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
        File.Copy(Environment.ProcessPath!,Path.Combine(dir,"AnfBalancer.exe"));
        File.WriteAllBytes(Path.Combine(dir,"Install-Controller.ps1"),Kit.Read("Install-Controller.ps1"));
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, RedirectStandardError = true, WorkingDirectory = AppContext.BaseDirectory
        };
        start.Environment["ANF_SETUP_ACCOUNT"] = user;
        start.Environment["ANF_SETUP_DIR"] = dir;
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("""
            $ErrorActionPreference='Stop'
            $exe=Join-Path $env:ANF_SETUP_DIR 'AnfBalancer.exe'
            $script=Join-Path $env:ANF_SETUP_DIR 'Install-Controller.ps1'
            foreach($f in @($exe,$script)){
                $sig=Get-AuthenticodeSignature -LiteralPath $f
                if($sig.Status -ne 'Valid' -or $sig.SignerCertificate.GetNameInfo('SimpleName',$false) -ne 'vanRoojen LLC'){throw 'Expected signed vanRoojen LLC release files together in the extracted folder'}
            }
            $imds='http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource=https%3A%2F%2Fmanagement.azure.com%2F'
            $null=Invoke-RestMethod -Headers @{Metadata='true'} -Uri $imds -TimeoutSec 5
            & $script -ServiceAccount $env:ANF_SETUP_ACCOUNT -LocalDiscovery
            """);
        using var proc = Process.Start(start) ?? throw new InvalidOperationException("Could not start Windows PowerShell.");
        var error = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0) throw new InvalidOperationException("Setup failed. Check VM identity, service logon rights and installer output. " + error);
        using var service = new ServiceController("AnfBalancer");
        if (service.Status != ServiceControllerStatus.Running) throw new InvalidOperationException("Check AnfBalancer service logon and Application events.");
        }
        finally
        {
            foreach(var name in new[]{"Install-Controller.ps1","AnfBalancer.exe"})
                try{File.Delete(Path.Combine(dir,name));}catch(IOException){}
            try{Directory.Delete(dir);}catch(IOException){}
        }
    }
}
