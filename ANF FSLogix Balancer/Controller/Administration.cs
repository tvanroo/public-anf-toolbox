using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Balancer;

sealed partial class Workspace
{
    TaskCompletionSource<bool>? review;
    static string PowerShell=>Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe");
    async Task Review(string title,string impact)
    {
        if(check || review!=null)throw new InvalidOperationException("Changes unavailable during verification.");
        var reply=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        review=reply;
        try
        {
            Send(new{review=new{title,impact}});
            if(!await reply.Task.WaitAsync(TimeSpan.FromMinutes(10)))throw new OperationCanceledException("Request canceled.");
        }
        finally{review=null;}
    }
    async Task<object> Preflight(bool repair)
    {
        string? problem=null,domain=null;
        try
        {
            domain=(await Kit.Run(PowerShell,"-NoProfile","-NonInteractive","-Command",
                "$ErrorActionPreference='Stop';$vm=Get-CimInstance Win32_ComputerSystem;if(!$vm.PartOfDomain -or !(Test-ComputerSecureChannel)){throw 'Domain trust unavailable'};$vm.Domain")).Trim();
        }catch(Exception){problem="Domain trust unavailable. This controller requires a domain-joined Azure VM.";}
        using var setup=new IdentitySetup();
        IdentitySetup.Result? identity=null;
        try{identity=repair?await setup.Repair(null,this,Review):await setup.Inspect(null);}
        catch(Exception ex) when(!repair){problem=(problem+" Azure identity check failed. "+ex.Message).Trim();}
        return new{problem,identity,domain};
    }

    static readonly PropertyInfo[] Editable=typeof(Options).GetProperties()
        .Where(p=>p.CanWrite && p.GetCustomAttribute<CategoryAttribute>()!=null &&
            p.GetCustomAttribute<BrowsableAttribute>()?.Browsable!=false).ToArray();

    static object Fields(Options options)=>Editable.Select(p=>new{
        key=p.Name,group=p.GetCustomAttribute<CategoryAttribute>()!.Category,
        label=p.GetCustomAttribute<DisplayNameAttribute>()?.DisplayName??Regex.Replace(p.Name,"(?<=[a-z])(?=[A-Z])"," "),
        help=p.GetCustomAttribute<DescriptionAttribute>()?.Description,
        value=p.GetValue(options),type=p.PropertyType.Name,
        choices=p.PropertyType.IsEnum?Enum.GetNames(p.PropertyType):null
    }).ToArray();

    static Options CopyPlan(Options o)=>JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(o))!;
    async Task<string> SavePlan(Snapshot snapshot,Options o)
    {
        if(snapshot.Mode=="Active")throw new InvalidOperationException("Pause the controller before changing an active plan.");
        o.Validate();
        if(snapshot.HostConfig.StartsWith("Local discovery only")&&!LabScope.Safe(o))
            throw new InvalidOperationException("Enable production controls before saving automatic actions.");
        var changes=Trail.Changes(snapshot.Settings,o).ToArray();
        if(changes.Length==0)return "Already saved. The revision is unchanged.";
        await Review("Save draft",ConsoleWindow.Impact(o)+"\r\nThis revision needs separate approval.\r\n\r\n"+string.Join("\r\n",changes));
        await AdminClient.Call<Snapshot>(new("save",snapshot.Version,o));
        return "Saved a new draft. Inventory is refreshing. The revision still needs approval.";
    }
    async Task<string> Advanced(Snapshot snapshot,JsonElement patch)
    {
        var o=CopyPlan(snapshot.Settings);
        foreach(var edit in patch.EnumerateObject())
        {
            var field=Editable.Single(f=>f.Name==edit.Name);
            var type=field.PropertyType;
            var value=edit.Value.Deserialize(type)??throw new InvalidDataException("Missing "+field.Name);
            if(type.IsEnum && !Enum.IsDefined(type,value) || value is DayOfWeek[] days && days.Any(d=>!Enum.IsDefined(d)))
                throw new InvalidDataException("Invalid "+field.Name);
            field.SetValue(o,value);
        }
        if(o.EnableStorageWrites && o.BalanceProfiles && !o.ExternalProtectionConfirmed)
            throw new InvalidOperationException("Protect other sign-in routes before allowing profile switches.");
        return await SavePlan(snapshot,o);
    }

    readonly HashSet<string> poolChoices=new(StringComparer.OrdinalIgnoreCase),hostChoices=new(StringComparer.OrdinalIgnoreCase);
    string[] selectedPools=[],selectedHosts=[];
    ShareChoice[] volumes=[];
    string? exportedKit,kitVersion;
    static void Launch(string path)=>Process.Start(new ProcessStartInfo(path){UseShellExecute=true});
    async Task<object?> Administration(string action,JsonElement msg,Snapshot s)
    {
        string Get(string key)=>msg.GetProperty(key).GetString()!.Trim();
        string[] Selected(string key)=>msg.GetProperty(key).Deserialize<string[]>()!;
        var o=s.Settings;
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        switch(action)
        {
            case "settingsSave":return await Advanced(s,msg.GetProperty("changes"));
            case "catalog":
            {
                using var azure=new Azure();
                var catalog=await azure.Discover(Get("group"),timeout.Token);
                poolChoices.UnionWith(catalog.Pools);hostChoices.UnionWith(catalog.Hosts);
                return new LabCatalog(poolChoices.Order().ToArray(),hostChoices.Order().ToArray(),catalog.Checks);
            }
            case "shares":
            {
                using var azure=new Azure();
                var pools=Selected("pools");var hosts=Selected("hosts");
                if(pools.Length==0||hosts.Length==0||!pools.All(poolChoices.Contains)||!hosts.All(hostChoices.Contains))
                    throw new InvalidOperationException("Select at least one discovered capacity pool and AVD host pool.");
                var found=await azure.Review(pools,hosts,timeout.Token);
                selectedPools=pools;selectedHosts=hosts;volumes=found;
                return found;
            }
            case "scopeSave":
            {
                if(!s.HostConfig.StartsWith("Local discovery only")||o.Sources().Length!=0)throw new InvalidOperationException("Guided scope replacement requires local discovery with no migration sources.");
                var paths=Selected("roots");
                if(paths.Length!=volumes.Length)throw new InvalidOperationException("Refresh volume discovery.");
                var draft=LabScope.Draft(selectedPools,selectedHosts,volumes.Select((v,i)=>(v,string.IsNullOrWhiteSpace(paths[i])?null:paths[i].Trim())));
                draft.Scope=o.Scope;
                return await SavePlan(s,draft);
            }
            case "hostSave":
            {
                var hosts=Selected("hosts");
                if(hosts.Length==0||hosts.Except(s.DiscoveredHosts??[],StringComparer.OrdinalIgnoreCase).Any())
                    throw new InvalidOperationException("Select a host in the latest inventory.");
                var draft=CopyPlan(o);
                var resolved=await Task.Run(()=>hosts.Select(h=>new NTAccount(h+"$").Translate(typeof(SecurityIdentifier)).Translate(typeof(NTAccount)).Value).ToArray());
                draft.Computers=o.Computers.Concat(resolved).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                return await SavePlan(s,draft);
            }
            case "certificates":
            {
                var dns=Dns.GetHostEntry(Environment.MachineName).HostName;
                return new{dns,items=Kit.Candidates(dns).Select(c=>new{c.Thumbprint,c.Subject,c.NotAfter}).ToArray()};
            }
            case "endpoint":
            {
                if(s.Pilot!=null)return "HTTPS already verified. Existing bindings kept.";
                var dns=Dns.GetHostEntry(Environment.MachineName).HostName;
                string thumb=Get("thumb");
                if(thumb!=""&&!Kit.Candidates(dns).Any(c=>c.Thumbprint==thumb))throw new InvalidOperationException("Refresh the certificates.");
                await Review("Prepare HTTPS",(thumb==""?"Generate a one-year, non-exportable pilot certificate.":"Use certificate "+thumb+".")+
                    $" Bind {dns} on port 8443 and grant the service access to the private key. This restarts the service. Firewall rules stay unchanged.");
                Connections.Audit(1016,"Requested HTTPS on "+dns);
                await Kit.Enable(dns,thumb==""?null:thumb);
                for(int i=0;i<10;i++){
                    await Task.Delay(2000);
                    if((await AdminClient.Call<Snapshot>(new("read"))).Pilot!=null){
                        Connections.Audit(1017,"Verified HTTPS identity on "+dns);
                        return "The controller loaded its certificate. Check host access before live delivery.";
                    }
                }
                return "Certificate setup returned. The controller has not confirmed the listener yet. Refresh before retrying.";
            }
            case "spn":case "spnRepair":
                if(action=="spnRepair")await Review("Register service name","Register the missing HTTP name and port on the running service account. Existing Active Directory registrations are preserved.");
                return await Connections.RunSpn(action=="spnRepair");
            case "unlock":
                await Review("Enable production controls","Remove the local discovery lock and restart the service. Observation and separate approval remain in force. Storage writes stay off.");
                var current=await AdminClient.Call<Snapshot>(new("read"));
                if(current.Version!=s.Version)throw new InvalidOperationException("Plan changed. Refresh first.");
                await Connections.Unlock(current);
                return "Production controls enabled. No automation was activated.";
            case "exportKit":
            {
                var live=msg.GetProperty("live").GetBoolean();
                if(live)await Review("Export live kit","Installing this kit allows approved hosts to change VHDLocations. Export does not assign policy.\r\n"+string.Join("\r\n",o.Computers));
                var latest=await AdminClient.Call<Snapshot>(new("read"));
                if(latest.Version!=s.Version)throw new InvalidOperationException("Refresh before exporting.");
                var output=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ANF Balancer","Deployment");
                Directory.CreateDirectory(output);
                exportedKit=Kit.Export(latest,output,!live);
                kitVersion=s.Version;
                Connections.Audit(1018,$"Exported {(live?"live":"audit")} kit for {s.Version}.");
                return exportedKit;
            }
            case "openKit":case "wrap":
                if(exportedKit==null||kitVersion!=s.Version)throw new InvalidOperationException("Export a kit for this revision first.");
                if(action=="wrap"&&!await Connections.PackageIntune(exportedKit))return "Packaging canceled.";
                Launch(exportedKit);return exportedKit;
            case "source-save":case "source-remove":
                await Review(action=="source-save"?"Check and register":"Remove registration",Get("path")+(action=="source-save"?
                    "\r\nThe service will read this trusted share and sample one container. No migration starts.":"\r\nOnly the registration is removed. Files remain unchanged."));
                return await AdminClient.Call<SourceResult>(new(action,s.Version,Offer:Get("path")),65);
            case "clearDraft":
                await Review("Clear migration rules","Disable profile copies and storage writes. Completed switches stay in place.");
                return await AdminClient.Call<SourceResult>(new("drain-clear",s.Version,Offer:"[]"),65);
            case "approve":case "abandon":
                if(action=="approve"&&s.Offer=="")throw new InvalidOperationException("No current offer.");
                await Review(action=="approve"?"Approve paid change":"Cancel unused pool plan",action=="approve"?s.OfferLabel:"Mark the unused controller-created pool for protected cleanup.");
                await AdminClient.Call<Snapshot>(new(action,s.Version,Offer:s.Offer));return "Request acknowledged. Check the event history.";
            case "events":return await Task.Run(Connections.ReadEvents);
            case "eventViewer":Launch(Path.Combine(Environment.SystemDirectory,"eventvwr.msc"));return null;
            case "diagnostics":
                using(var file=new SaveFileDialog{FileName="balancer-diagnostics.json",Filter="JSON file|*.json"}){
                    if(file.ShowDialog(this)!=DialogResult.OK)return "Export canceled.";
                    await File.WriteAllTextAsync(file.FileName,s.Diagnostics);
                    return "Saved "+file.FileName;
                }
            default:return await Monitoring(action,msg);
        }
    }
}
