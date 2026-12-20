using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Net;
using System.Text.Json;
using System.Security.Principal;
namespace Balancer;

sealed partial class Connections : Form
{
    const string Provider="ANF.FSLogixBalancer";
    readonly MonitorAzure azure=new();
    readonly TextBox notes=new(){Dock=DockStyle.Bottom,Height=168,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Vertical};
    readonly TabControl tabs=new(){Dock=DockStyle.Fill};
    readonly ComboBox workspace=new(){Width=780,DropDownStyle=ComboBoxStyle.DropDown};
    readonly ComboBox certificates=new(){Width=780,DropDownStyle=ComboBoxStyle.DropDownList};
    readonly TextBox action=new(){Width=780,PlaceholderText="Optional Azure action group resource ID for the four alert rules"};
    readonly CheckBox agent=new(){Text="Install Azure Monitor Agent on this VM",AutoSize=true};
    readonly CheckBox live=new(){Text="Export live policy instead of a read-only pilot",AutoSize=true};
    readonly Label info=new(){AutoSize=true,MaximumSize=new Size(775,0)};
    readonly Func<Task<Snapshot>> refresh;
    readonly Func<Snapshot,string[],Task<Snapshot>> approveHosts;
    Snapshot state;
    MonitorPlan? vm;
    Guid marker;
    string? kit;
    string dns="";
    string? workbookId;
    string[] thumbs=[];
    public static void Audit(int id,string detail) =>
        EventLog.WriteEntry(Provider,Trail.Line(WindowsIdentity.GetCurrent().Name,detail,"setup","local",Guid.NewGuid().ToString("N")),
            id>=4000 ? EventLogEntryType.Warning : EventLogEntryType.Information,id);
    public void SelectSection(int index)=>tabs.SelectedIndex=index;
    public Connections(Snapshot snapshot,Func<Task<Snapshot>> reload, Func<Snapshot,string[],Task<Snapshot>> saveHosts)
    {
        state=snapshot; refresh=reload; approveHosts=saveHosts;
        Text="ANF FSLogix Balancer   /   Setup and verification"; Size=new Size(930,820); MinimumSize=new Size(720,630);
        StartPosition=FormStartPosition.CenterParent; Font=new Font("Segoe UI",10);
        Controls.Add(tabs); Controls.Add(notes);
        AddReadiness();
        AddDrain();
        AddSources();
        var monitor=Page("Azure Monitor");
        Heading(monitor,"1   Select a workspace", "Use a workspace in this resource group, paste a full workspace ID followed by | and its region, or create a dedicated 30-day workspace. Existing workspace retention is unchanged.");
        monitor.Controls.Add(workspace);
        monitor.Controls.Add(agent);
        monitor.Controls.Add(action);
        Heading(monitor,"2   Review and deploy", "Collect this controller’s Application events only. Include a workbook and optional alerts for controller silence, agent silence, host drift and operation faults. Enable alerts after ingestion is verified. Azure charges apply.");
        Row(monitor,("Review plan",Review),("Export for Azure portal",ExportTemplate),("Deploy with VM identity",Deploy));
        Heading(monitor,"3   Confirm ingestion","Send a unique test, allow time for ingestion, then check that same event in Log Analytics. The test does not trigger a notification.");
        Row(monitor,("Send test",Test),("Check ingestion",Verify),("Open Logs + copy query",Logs),("Open workbook",OpenWorkbook));
        var hosts=Page("Group Policy and Intune");
        Heading(hosts,"1   Secure the controller","Use a dedicated server certificate from Local Computer or generate a non-exportable lab key. Setup reserves HTTPS port 8443 and restarts the service. Limit firewall and NSG access to approved hosts.");
        hosts.Controls.Add(certificates);
        Row(hosts,("Prepare HTTPS",Prepare),("Select pilot hosts",SelectHosts),("Refresh settings",RefreshState));
        hosts.Controls.Add(info);
        Heading(hosts,"2   Create a deployment kit","Start with the read-only pilot. The package includes the signed helper, controller identity, allowed computers, GPO startup script, Intune instructions and verification tools. No policy is linked or assigned here.");
        hosts.Controls.Add(live);
        Row(hosts,("Export kit",ExportKit),("Package for Intune",Wrap),("Open kit",ShowKit));
        Heading(hosts,"3   Check the pilot","Run Test-Deployment.ps1 -RunNow from the exported Host folder on a target. Check the computer name, last contact and ordered paths before wider assignment.");
        Row(hosts,("Check host results",Evidence),("Open Intune",()=>Open("https://intune.microsoft.com/")));
        var audit=Page("Event history");
        Heading(audit,"Windows Application log","Filter on ANF.FSLogixBalancer. The latest events below are read from Windows, including results from earlier service runs. Use Event Viewer for earlier entries and export.");
        Row(audit,("Read events",History),("Open Event Viewer",()=>Open(Path.Combine(Environment.SystemDirectory,"eventvwr.msc"))));
        audit.Controls.Add(history);
        Shown+=async(_,_)=>await Busy(Init);
        FormClosed+=(_,_)=>azure.Dispose();
        FormClosing+=(_,e)=>{if(!tabs.Enabled)e.Cancel=true;};
    }
    readonly TextBox history=new(){Multiline=true,ReadOnly=true,Width=790,Height=370,ScrollBars=ScrollBars.Vertical};
    FlowLayoutPanel Page(string name)
    {
        var flow=new FlowLayoutPanel {Dock=DockStyle.Fill,FlowDirection=FlowDirection.TopDown,WrapContents=false,AutoScroll=true,Padding=new Padding(15)};
        tabs.TabPages.Add(new TabPage(name){Controls={flow}});
        return flow;
    }
    static void Heading(Control panel,string title,string explanation)
    {
        panel.Controls.Add(new Label{Text=title,AutoSize=true,Font=new Font("Segoe UI",12,FontStyle.Bold),Margin=new Padding(3,12,3,2)});
        panel.Controls.Add(new Label{Text=explanation,AutoSize=true,MaximumSize=new Size(780,0)});
    }
    void Row(Control parent,params (string Text,Func<Task> Action)[] actions)
    {
        var row=new FlowLayoutPanel{AutoSize=true,MaximumSize=new Size(800,0)};
        foreach(var item in actions)
        {
            var b=ConsoleWindow.ButtonFor(item.Text,async()=>await Busy(item.Action),row.Controls.Count==0);
            row.Controls.Add(b);
        }
        parent.Controls.Add(row);
    }
    async Task Busy(Func<Task> fn)
    {
        tabs.Enabled=false;
        try {await fn();}
        catch(Exception ex)
        {
            notes.Text=ex.Message;
            try { Audit(4102,$"Setup action {fn.Method.Name} failed. {ex.GetType().Name}. Review setup results on the controller."); }
            catch {notes.AppendText("\r\nWindows Application logging unavailable.");}
        }
        finally {tabs.Enabled=true;}
    }
    static Task Open(string path){ Process.Start(new ProcessStartInfo(path){UseShellExecute=true}); return Task.CompletedTask; }
    static bool Confirm(string message)=>MessageBox.Show(message,"Review changes",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)==DialogResult.Yes;
    async Task Init()
    {
        ShowScope();
        await Sources("sources");
        dns=Dns.GetHostEntry(Environment.MachineName).HostName;
        var available=Kit.Candidates(dns);
        thumbs=available.Select(c=>c.Thumbprint).ToArray();
        foreach(var c in available) certificates.Items.Add($"{c.Subject}   {c.NotAfter:d}   {c.Thumbprint}");
        certificates.Items.Add($"Generate a one-year pilot certificate for {dns}");
        certificates.SelectedIndex=0;
        vm=await azure.Identify();
        workspace.Items.Add("Create "+vm.NewWorkspace);
        workspace.SelectedIndex=0;
        var (items,installed)=await azure.Discover(vm);
        foreach(var ws in items) workspace.Items.Add(ws);
        if(items.Length>0) workspace.SelectedIndex=1;
        agent.Checked=!installed; agent.Enabled=!installed;
        notes.Text=$"Controller {vm.Vm}\r\n{items.Length} workspaces visible in the VM resource group. Confirm the destination and check existing collection rules to avoid duplicate ingestion.";
    }
    MonitorPlan Plan()
    {
        var m=vm??throw new InvalidOperationException("VM metadata not available.");
        var parts=workspace.Text.Split('|',StringSplitOptions.TrimEntries);
        var p=m with { Agent=agent.Checked, ActionGroup=action.Text.Trim() };
        if(workspace.SelectedIndex!=0)
        {
            if(parts.Length!=2)throw new InvalidOperationException("Enter workspace resource ID | region");
            p=p with { Create=false, Workspace=parts[0], WorkspaceRegion=parts[1] };
        }
        p.Validate();
        return p;
    }
    internal static string Summary(MonitorPlan p)=>$"""
        VM   {p.Vm}
        {(p.Create?"Create":"Use")}   {p.Workspace}  ({p.WorkspaceRegion})
        Install AMA   {p.Agent}    Rule and association   {p.Prefix}    Workbook   Yes
        {(p.ActionGroup==""?"No new alert rules. Existing alerts remain.":"Four enabled alert rules routed to "+p.ActionGroup)}
        Incremental deployment. Resources with these names may be updated. Ingestion and alerts can incur charges.
        """;
    Task Review(){notes.Text=Summary(Plan());return Task.CompletedTask;}
    Task ExportTemplate()
    {
        var p=Plan();
        using var dialog=new SaveFileDialog{Filter="ARM template|*.json",FileName=p.Prefix+".json"};
        if(dialog.ShowDialog()!=DialogResult.OK)return Task.CompletedTask;
        File.WriteAllText(dialog.FileName,p.Template(Kit.Template).ToJsonString(Engine.Pretty));
        notes.Text=$"Build your own template > Load file > {dialog.FileName} > Save. Choose the controller resource group {p.VmGroup}, then Review + create. Return here to test ingestion.";
        Audit(1012,"Exported Azure Monitor template for "+p.Workspace);
        return Open("https://portal.azure.com/#create/Microsoft.Template");
    }
    async Task Deploy()
    {
        var p=Plan();
        if(!Confirm(Summary(p)+"\r\nDeploy now using this VM’s managed identity?"))return;
        Audit(1013,"Requested Azure deployment. "+Summary(p));
        notes.Text="Deploying. Check Azure resource group deployments for progress.";
        workbookId=await azure.Deploy(p,p.Template(Kit.Template));
        Audit(1014,"Azure confirmed deployment. Workbook "+workbookId);
        notes.Text="Azure confirmed deployment. Send a test and check ingestion before enabling alerts.";
    }
    Task Test()
    {
        marker=Guid.NewGuid();
        Audit(1002,"Azure Monitor delivery test "+marker.ToString("D"));
        notes.Text=$"Local Application event 1002 written. Marker {marker:D}. Check ingestion in a few minutes.";
        return Task.CompletedTask;
    }
    Guid Marker()=>marker!=Guid.Empty?marker:throw new InvalidOperationException("Send a test first.");
    async Task Verify()
    {
        var p=Plan();
        bool ok=await azure.Verify(p,Marker());
        notes.Text=ok?"Verified the exact event, source and VM in the selected workspace.":"No matching event yet. Wait for ingestion, then check agent health, DCR association and workspace.";
        Audit(1015,$"Ingestion verified={ok} Marker={marker} Workspace={p.Workspace}");
    }
    Task Logs(){var p=Plan();Clipboard.SetText(p.Query(Marker()));notes.Text="Paste the copied query into Logs. One matching row verifies the event.";return Open("https://portal.azure.com/#resource"+p.Workspace+"/logs");}
    Task OpenWorkbook()=>Open(workbookId==null?"https://portal.azure.com/#view/Microsoft_Azure_Monitoring/AzureMonitoringBrowseBlade/~/workbooks":"https://portal.azure.com/#resource"+workbookId);
    void ShowScope()
    {
        info.Text=$"{state.Pilot?.Endpoint??"No verified endpoint"}   •   {state.Settings.Computers.Length} computers   •   {state.Settings.Paths.Length} paths   •   {state.Mode}";
        live.Enabled=state.Mode=="Active" && state.PublishedList!=null;
        if(!live.Enabled)live.Checked=false;
    }
    async Task RefreshState(){state=await refresh();ShowScope();notes.Text=state.Status;}
    async Task SelectHosts()
    {
        await RefreshState();
        if (!state.HostConfig.StartsWith("Local discovery only",StringComparison.Ordinal)) throw new InvalidOperationException("Review approved computer accounts in Settings on a live installation.");
        var found=state.DiscoveredHosts??[];
        if (found.Length==0) throw new InvalidOperationException("Save the AVD pool and run a complete scan first.");
        using var dialog=new Form { Text="Select pilot computers",Size=new Size(560,480),StartPosition=FormStartPosition.CenterParent };
        var hosts=new CheckedListBox{Dock=DockStyle.Fill,CheckOnClick=true};
        foreach (var h in found.Where(h=>!state.Settings.Computers.Any(c=>Options.Short(c)==h))) hosts.Items.Add(h);
        if(hosts.Items.Count==0){notes.Text="All discovered hosts are already on the approved list.";return;}
        var add=new Button{Text="Resolve and review selected accounts",Dock=DockStyle.Bottom,Height=42,DialogResult=DialogResult.OK};
        dialog.Controls.Add(hosts);dialog.Controls.Add(add);
        if(dialog.ShowDialog()!=DialogResult.OK || hosts.CheckedItems.Count==0)return;
        var selected=hosts.CheckedItems.Cast<string>().ToArray();
        var resolved=await Task.Run(()=>selected.Select(h=>new NTAccount(h+"$").Translate(typeof(SecurityIdentifier)).Translate(typeof(NTAccount)).Value).ToArray());
        if(!Confirm("Add these computer accounts to the discovery draft? Verify each domain before saving.\r\n"+string.Join("\r\n",resolved)))return;
        state=await approveHosts(state,state.Settings.Computers.Concat(resolved).ToArray());
        ShowScope();
    }
    async Task Prepare()
    {
        await RefreshState();
        if(state.Pilot!=null) {notes.Text="HTTPS is already configured. Export the public certificate and host files with Export kit.";return;}
        if(certificates.SelectedIndex<0) throw new InvalidOperationException("Select a certificate.");
        string? thumb=certificates.SelectedIndex<thumbs.Length?thumbs[certificates.SelectedIndex]:null;
        if(!Confirm($"{certificates.Text}\r\nGrant the service identity read access to this dedicated key, bind https://{dns}:8443/anf/ and restart the service? Discovery remains locked. No firewall rules are changed.")) return;
        Audit(1016,"Preparing pilot endpoint for "+dns+" using "+(thumb??"a new pilot key"));
        var result=await Kit.Enable(dns,thumb);
        await RefreshState();
        Audit(1017,"HTTPS listener prepared. "+result);
        notes.Text=result+"\r\nIf the key is still loading, wait for a scan and refresh. Only allow TCP 8443 from the selected hosts.";
    }
    async Task ExportKit()
    {
        await RefreshState();
        using var dialog=new FolderBrowserDialog{Description="Choose a protected output directory"};
        if(dialog.ShowDialog()!=DialogResult.OK)return;
        if(live.Checked && !Confirm("This package can update VHDLocations. Confirm live pilot assignment."))return;
        kit=Kit.Export(state,dialog.SelectedPath,!live.Checked);
        Audit(1018,$"Exported {(live.Checked?"live":"read-only pilot")} kit for {state.Settings.Scope} version {state.Version}. Audience {state.Settings.Computers.Length}.");
        notes.Text=kit+"\r\nOpen Start here.txt. For GPO use Host\\Startup.cmd with the entire Host directory on your protected share. For Intune choose Package for Intune.";
        await ShowKit();
    }
    string Folder()=>kit??throw new InvalidOperationException("Export a kit first.");
    Task ShowKit()=>Open(Folder());
    async Task Wrap()
    {
        if(await PackageIntune(Folder()))await ShowKit();
    }
    internal static async Task<bool> PackageIntune(string dir)
    {
        using var dlg=new OpenFileDialog{Filter="Microsoft Win32 Content Prep Tool|IntuneWinAppUtil.exe"};
        if(dlg.ShowDialog()!=DialogResult.OK)return false;
        var tool=dlg.FileName;
        await Kit.Run(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"),
            "-NoProfile","-NonInteractive","-Command",
            "$s=Get-AuthenticodeSignature -LiteralPath '"+tool.Replace("'","''")+
            "'; if($s.Status -ne 'Valid' -or $s.SignerCertificate.Subject -notlike '*O=Microsoft Corporation,*'){throw 'Use the signed Microsoft tool'}");
        await Kit.Run(tool,"-c",Path.Combine(dir,"Host"),"-s","Startup.cmd","-o",Path.Combine(dir,"Intune"),"-q");
        if(!Directory.EnumerateFiles(Path.Combine(dir,"Intune"),"*.intunewin").Any())throw new InvalidOperationException("No package produced.");
        Audit(1019,"Intune package prepared.");
        return true;
    }
    async Task Evidence()
    {
        await RefreshState();
        notes.Text=state.Status+"\r\n"+state.Probes;
    }

    Task History()
    {
        history.Text=ReadEvents();
        return Task.CompletedTask;
    }
    internal static string ReadEvents()
    {
        using var reader=new EventLogReader(new EventLogQuery("Application",PathType.LogName,
            "*[System[Provider[@Name='ANF.FSLogixBalancer']]]"){ReverseDirection=true});
        var rows=new List<string>();
        while(rows.Count<100)
        {
            using var entry=reader.ReadEvent();
            if(entry==null)break;
            rows.Add($"{entry.TimeCreated?.ToUniversalTime():u}   {entry.Id}   {entry.LevelDisplayName}\r\n{entry.FormatDescription()}");
        }
        return string.Join("\r\n\r\n",rows);
    }
}
