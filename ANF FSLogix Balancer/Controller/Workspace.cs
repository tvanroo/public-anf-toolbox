using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using System.Text.Json;
using System.Reflection;
namespace Balancer;

sealed partial class Workspace : Form
{
    readonly WebView2 browser=new(){Dock=DockStyle.Fill};
    readonly bool check;
    bool busy;
    Snapshot? state;
    string[] known=[];
    public Workspace(bool test)
    {
        check=test;
        operatorAzure.UseOperator();
        Disposed+=(_,_)=>operatorAzure.Dispose();
        Text=$"ANF FSLogix Balancer    •    {Environment.MachineName}    •    v1.3.0";
        Icon=System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        StartPosition=FormStartPosition.CenterScreen;
        MinimumSize=new Size(820,600);
        ClientSize=new Size(1240,820);
        Controls.Add(browser);
        Shown+=async(_,_)=>await Start();
        FormClosing+=(_,e)=>{if(busy && !check)e.Cancel=true;};
    }
    async Task Start()
    {
        try
        {
            if(check)Environment.ExitCode=1;
            var profile=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ANF Balancer","Web");
            if(!check)
            {
                try{_=CoreWebView2Environment.GetAvailableBrowserVersionString();}
                catch(WebView2RuntimeNotFoundException)
                {
                    Confirm("Install Microsoft WebView2","The new console uses Microsoft Edge WebView2. Download and install the Microsoft-signed Evergreen runtime on this computer? Cancel opens the compatibility console.");
                    await Kit.Run(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"),"-NoProfile","-NonInteractive","-Command","""
                        $ErrorActionPreference='Stop'
                        $file=Join-Path $env:ProgramFiles ("ANF-WebView-"+[guid]::NewGuid()+".exe")
                        (New-Object Net.WebClient).DownloadFile('https://go.microsoft.com/fwlink/p/?LinkId=2124703',$file)
                        $sig=Get-AuthenticodeSignature $file
                        if($sig.Status -ne 'Valid' -or $sig.SignerCertificate.GetNameInfo('SimpleName',$false) -ne 'Microsoft Corporation'){throw 'Unverified bootstrapper'}
                        $proc=Start-Process $file -ArgumentList '/silent /install' -PassThru -Wait
                        if($proc.ExitCode -ne 0){throw 'WebView setup failed'}
                        """);
                }
            }
            var env=await CoreWebView2Environment.CreateAsync(null,profile);
            await browser.EnsureCoreWebView2Async(env);
            var core=browser.CoreWebView2;
            core.Settings.AreDevToolsEnabled=false;
            core.Settings.AreDefaultContextMenusEnabled=false;
            core.Settings.AreHostObjectsAllowed=false;
            core.Settings.AreBrowserAcceleratorKeysEnabled=false;
            core.NewWindowRequested+=(_,e)=>e.Handled=true;
            core.PermissionRequested+=(_,e)=>e.State=CoreWebView2PermissionState.Deny;
            core.DownloadStarting+=(_,e)=>e.Cancel=true;
            core.NavigationStarting+=(_,e)=>e.Cancel=e.Uri!="about:blank" && !e.Uri.StartsWith("data:text/html",StringComparison.OrdinalIgnoreCase);
            core.WebMessageReceived+=async(_,e)=>{
                if(e.Source!="about:blank")return;
                if(busy)
                {
                    if(review!=null)
                    {
                        using var reply=JsonDocument.Parse(e.WebMessageAsJson);
                        if(reply.RootElement.TryGetProperty("approval",out var accepted))
                            review.TrySetResult(accepted.ValueKind==JsonValueKind.True);
                    }
                    return;
                }
                busy=true;
                try
                {
                    using var json=JsonDocument.Parse(e.WebMessageAsJson);
                    var msg=json.RootElement;
                    var action=msg.GetProperty("action").GetString()!;
                    if(action=="rendered")
                    {
                        if(check)
                        {
                            var info=await core.ExecuteScriptAsync("JSON.stringify(checkScreens())");
                            if(info!="\"[4,11,true]\"")throw new InvalidOperationException("Workflow layout failed");
                            _=Kit.Read("Install-Controller.ps1");
                            _=Kit.Template;
                            using var setup=new IdentitySetup();
                            var access=await setup.Inspect(state!.Settings);
                            Connections.Audit(1111,$"Workspace rendered. Verified four administration screens and 11 navigation items. Verified {access.Passed.Length} Azure scopes, denied {access.Missing.Length}, identity pending {access.NeedsIdentity}.");
                            Environment.ExitCode=0;
                            Close();
                        }
                        return;
                    }
                    if(check && action!="read")return;
                    if(!Wizard.Installed && action!="install")
                    {
                        if(action is not ("read" or "firstRepair"))throw new InvalidOperationException("Install the local service first.");
                        Send(new{action,first=true,host=Environment.MachineName,result=await Preflight(action=="firstRepair")});
                        return;
                    }
                    object? result=await DispatchRequest(action,msg);
                    state=await AdminClient.Call<Snapshot>(new("read"));
                    var o=state.Settings;
                    known=o.Mappings().Values.Select(v=>v.Path).Concat(o.Sources()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    if(result is SourceResult r)
                        known=known.Concat(r.Paths).Concat(r.Inventory?.Choices.Select(x=>x.Path)??[]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    Send(new{action,result,known,fields=Fields(o),discovered=state.DiscoveredHosts??[],endpoint=state.Pilot?.Endpoint,
                        fresh=state.Diagnostics.Contains("DeliveryReady") && JsonDocument.Parse(state.Diagnostics).RootElement.GetProperty("DeliveryReady").GetBoolean(),
                        offer=state.Offer==""?"":state.OfferLabel,host=Environment.MachineName,state.Mode,state.Status,state.Version,state.Activity,state.Inventory,state.Order,state.Probes,
                        locked=state.HostConfig.StartsWith("Local discovery only"),deadline=state.Deadline,published=state.PublishedList?.Revision,
                        paths=o.Mappings().Values.Select(v=>v.Path),sources=o.Sources(),o.Finish,o.Placement,o.BalanceProfiles,o.EnableStorageWrites,
                        o.ExternalProtectionConfirmed,o.BatchSize,o.Schedule,o.TimeZone,o.LocalStart,o.LocalEnd,o.Days,o.AfterSwitch,o.KeepOriginalDays,
                        o.Capacity,o.Throughput,o.OptimizePools,o.Computers,o.Preset});
                }
                catch(Exception ex)
                {
                    if(check){Connections.Audit(4102,"Workspace test "+ex.GetType().Name+" "+ex.Message);Close();return;}
                    if(Wizard.Installed && ex is not OperationCanceledException)try{Connections.Audit(4102,"Workspace request failed. "+ex.GetType().Name);}catch{}
                    Send(new{error=ex is global::Azure.Identity.AuthenticationFailedException?"Microsoft sign-in did not complete. Retry with an administrator for this subscription.":ex.Message});
                }
                finally{busy=false;}
            };
            using var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("Workspace.html")!;
            using var reader=new StreamReader(stream);
            core.NavigateToString(reader.ReadToEnd());
        }
        catch(Exception ex)
        {
            try{Connections.Audit(4102,"Workspace initialization failed. "+ex.GetType().Name+" "+ex.Message);}catch{}
            if(!check)
            {
                Hide();
                if(!Wizard.Installed){using var wizard=new Wizard(true);if(wizard.ShowDialog()!=DialogResult.OK){Close();return;}}
                using var fallback=new ConsoleWindow();fallback.ShowDialog();
            }
            Close();
        }
    }
    void Send(object payload)=>browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload));
    void Confirm(string title,string impact)
    {
        if(MessageBox.Show(this,impact,title,MessageBoxButtons.OKCancel,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.OK)
            throw new OperationCanceledException("Canceled. No request was submitted.");
    }
    async Task<object?> DispatchRequest(string action,JsonElement msg)
    {
        if(action=="read")return null;
        if(action=="install")
        {
            if(Wizard.Installed)throw new InvalidOperationException("Already installed. Refresh the console.");
            string account=msg.GetProperty("account").GetString()!.Trim();
            await Review("Install service",$"Run AnfBalancer automatically on this VM as {account}. Grant service logon and create local program and data folders. Discovery starts with storage writes disabled.");
            await Wizard.InstallService(account);
            return "Controller installed. Choose your Azure resources.";
        }
        var s=state??throw new InvalidOperationException("Refresh the controller connection.");
        var o=s.Settings;
        switch(action)
        {
            case "sources":return await AdminClient.Call<SourceResult>(new("sources"),65);
            case "preview":case "migration":case "folders":
                var selected=msg.GetProperty("selected").Deserialize<string[]>()!;
                if(selected.Length==0 || selected.Except(known,StringComparer.OrdinalIgnoreCase).Any())throw new InvalidDataException("Select a reported or registered source.");
                var finish=(MigrationFinish)msg.GetProperty("finish").GetInt32();
                if(!Enum.IsDefined(finish))throw new InvalidDataException();
                if(action=="folders")await Review("Prepare private folders","Create missing service-only holding folders on the saved source and destination shares? Existing permissions stay unchanged.");
                else await Review("Confirm trusted SMB sources",string.Join(Environment.NewLine,selected)+(action=="preview"?"\r\nRead these shares using the service account?":"\r\nSave these sources and disable profile copies and storage writes?"));
                var command=action=="folders"?"drain-vaults":action=="migration"?"drain-save":"drain-preview";
                return await AdminClient.Call<SourceResult>(new(command,s.Version,Offer:JsonSerializer.Serialize(selected),Finish:finish),65);
            case "checks":case "repair":
                using(var setup=new IdentitySetup())
                {
                    var identity=action=="checks"?await setup.Inspect(o):await setup.Repair(o,this,Review);
                    var readiness=await AdminClient.Call<string[]>(new("readiness"),95);
                    return new{identity,readiness};
                }
            case "rules":
                var draft=JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(o))!;
                draft.Placement=msg.GetProperty("automatic").GetBoolean()?Mode.Automatic:Mode.Recommend;
                draft.Schedule=(ScheduleMode)msg.GetProperty("schedule").GetInt32();
                if(!Enum.IsDefined(draft.Schedule))throw new InvalidDataException();
                draft.Days=msg.GetProperty("days").Deserialize<DayOfWeek[]>()!;
                if(draft.Days.Any(d=>!Enum.IsDefined(d)))throw new InvalidDataException();
                draft.LocalStart=msg.GetProperty("start").GetString()!;
                draft.LocalEnd=msg.GetProperty("end").GetString()!;
                draft.BalanceProfiles=msg.GetProperty("copies").GetBoolean();
                draft.ExternalProtectionConfirmed=msg.GetProperty("protected").GetBoolean();
                draft.EnableStorageWrites=msg.GetProperty("writes").GetBoolean();
                draft.BatchSize=msg.GetProperty("batch").GetInt32();
                draft.Preset=(Sensitivity)msg.GetProperty("preset").GetInt32();
                if(!Enum.IsDefined(draft.Preset))throw new InvalidDataException();
                if(o.Preset!=draft.Preset)draft.Customize=false;
                if(draft.BalanceProfiles && (!draft.ExternalProtectionConfirmed||!draft.EnableStorageWrites||draft.Placement!=Mode.Automatic))
                    throw new InvalidOperationException("Copies require automatic ordering, protected sign-ins and storage writes.");
                draft.Validate();
                if(s.Mode=="Active")throw new InvalidOperationException("Pause before changing an active plan.");
                await Review("Save a new draft",ConsoleWindow.Impact(draft)+"\r\nChanged settings require approval again.");
                await AdminClient.Call<Snapshot>(new("save",s.Version,draft));return null;
            case "accept":case "end":case "pause":case "scan":
                if(action!="scan")await Review(action=="pause"?"Pause automation":"Confirm activation",action=="pause"?"Suspend automation at the next safe boundary? Hosts keep their last policy.":
                    ConsoleWindow.Impact(o)+(action=="end"?"\r\nEnd observation now? An accepted revision can start immediately.":"\r\nAccept this revision? It can run once observation ends."));
                await AdminClient.Call<Snapshot>(new(action,s.Version));return null;
            default:return await Administration(action,msg,s);
        }
    }
}
