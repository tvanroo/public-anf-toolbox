using System.Security.Principal;
using System.Security.AccessControl;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.ServiceProcess;

namespace Balancer;

record DrainProgress(int Completed,long Bytes);
sealed partial class Engine
{
    async Task<SourceResult> DrainRequest(Request req,string caller,CancellationToken ct)
    {
        var state=Respond(new Request("read"),caller);
        if(state.Version!=req.Expected)throw new InvalidOperationException("Refresh before changing a drain.");
        var o=JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(state.Settings))!;
        string key="smb-sources/"+o.Scope;
        var known=db.Read<string[]>(key)??[];
        if(req.Command=="drain-pause")
        {
            Respond(new Request("pause",state.Version),caller);
            return new(known,"Controller paused. Review pending stages before resuming.");
        }
        var selected=JsonSerializer.Deserialize<string[]>(req.Offer)??[];
        var mapped=o.Mappings().Values.Select(v=>v.Path).ToArray();
        var sources=selected.Select(p=>mapped.FirstOrDefault(m=>m.Equals(p,StringComparison.OrdinalIgnoreCase))??p).ToArray();
        if(sources.Length==0 && req.Command!="drain-clear")throw new InvalidOperationException("Select at least one source.");
        if(req.Command=="drain-clear")
        {
            if(state.PublishedList!=null && o.Sources().Except(mapped,StringComparer.OrdinalIgnoreCase).Any())
                throw new InvalidOperationException("An external root still requires reviewed retirement. Pause the controller to stop drain activity.");
            o.DrainSources=null;
            o.Finish=MigrationFinish.Hold;
            o.BalanceProfiles=false;
            o.EnableStorageWrites=false;
            Respond(new Request("save",state.Version,o),caller);
            return new(known,"Cleared drain draft and disabled storage writes. No files or host settings were removed.");
        }
        o.HoldFinalOrder=false;
        o.DrainSources=sources;
        o.Finish=req.Finish;
        o.Validate();
        var order=o.Ordered(mapped);
        if(req.Command=="drain-vaults")
        {
            if(boot.LocalDiscovery || state.Mode=="Active" || !sources.SequenceEqual(state.Settings.Sources()))
                throw new InvalidOperationException("Save the exact selection and enable production controls first. Pause before preparing folders.");
            var acl=new DirectorySecurity();
            acl.SetAccessRuleProtection(true,false);
            acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
            foreach(var root in order)
            {
                ct.ThrowIfCancellationRequested();
                if(!Directory.Exists(root) || (File.GetAttributes(root)&FileAttributes.ReparsePoint)!=0)throw new IOException("Check SMB root "+root);
                var vault=Path.Combine(root,".anf-balancer");
                if(!WindowsFiles.Exists(vault))
                {
                    Event(1114,caller,"Preparing private holding folder "+vault);
                    new DirectoryInfo(vault).Create(acl);
                }
                _=WindowsFiles.Vault(root);
                Event(1114,caller,"Verified private holding folder "+vault);
            }
            return new(known,$"Verified private folders on {order.Length} roots. Existing permissions unchanged.");
        }
        var report=new List<string>();
        int remaining=0,other=0;
        long bytes=0;
        await Task.Run(()=>{
            foreach(var path in sources)
            {
                ct.ThrowIfCancellationRequested();
                report.Add(path+"   "+ProbeSource(path));
                int profiles=0;
                foreach(var d in new DirectoryInfo(path).EnumerateDirectories())
                {
                    ct.ThrowIfCancellationRequested();
                    if(Drain.Infrastructure(d.Name,d.Attributes,mapped.Contains(path,StringComparer.OrdinalIgnoreCase)))continue;
                    if((d.Attributes&FileAttributes.ReparsePoint)!=0 || !Regex.IsMatch(d.Name,@"(?:^|_)S-1-5-21-\d+-\d+-\d+-\d+(?:_|$)",RegexOptions.IgnoreCase))
                    {other++;continue;}
                    var files=d.EnumerateFiles().Where(f=>Path.GetExtension(f.Name).ToLowerInvariant() is ".vhdx" or ".vhd").Take(2).ToArray();
                    if(files.Length!=1 || (files[0].Attributes&FileAttributes.ReparsePoint)!=0){other++;continue;}
                    bytes+=files[0].Length;
                    profiles++;
                }
                remaining+=profiles;
                report.Add($"{profiles} profiles remaining on {path}");
            }
            foreach(var root in order)
            {
                ct.ThrowIfCancellationRequested();
                try{_=WindowsFiles.Vault(root);}
                catch(Exception){report.Add("Check private .anf-balancer folder and ACL on "+root);}
            }
        },ct).WaitAsync(TimeSpan.FromSeconds(50),ct);
        ct.ThrowIfCancellationRequested();
        if(req.Command=="drain-save")
        {
            if(state.Mode=="Active")throw new InvalidOperationException("Pause before editing the drain.");
            if(state.Settings.Sources().Length==0)
            {
                o.AfterSwitch=Original.Timed;
                o.KeepOriginalDays=7;
            }
            o.EnableStorageWrites=false;
            o.BalanceProfiles=false;
            o.ExternalProtectionConfirmed=false;
            known=known.Concat(sources).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            db.Save((key,known));
            Respond(new Request("save",req.Expected,o),caller);
            report.Insert(0,"Drain draft saved. Storage writes are off. Review the plan before acceptance.");
        }
        var current=state.Settings.Sources().SequenceEqual(sources,StringComparer.OrdinalIgnoreCase);
        var done=current ? db.Read<DrainProgress>("drain-progress/"+storage.Mapping.Resolve(state.Settings).Version()) : null;
        var flights=db.Read<List<Flight>>("copies")??[];
        report.Insert(0,$"{remaining} remaining ({bytes/1073741824d:F2} GiB)   •   {other} folders to review   •   {done?.Completed??0} verified this plan ({(done?.Bytes??0)/1073741824d:F2} GiB)");
        report.Add("Journal   "+(flights.Count==0?"No pending copies":string.Join(", ",flights.GroupBy(f=>f.State).Select(g=>g.Count()+" "+g.Key))));
        report.Add("Destination priority from current ranking, then draining sources");
        Ranking currentRank;
        lock(gate) currentRank=ranking;
        var ranked=currentRank.Order.Where(p=>mapped.Contains(p,StringComparer.OrdinalIgnoreCase)).Concat(mapped).Distinct(StringComparer.OrdinalIgnoreCase);
        report.AddRange(o.Ordered(ranked).Select(p=>(o.IsSource(p)?"Drain   ":"Active   ")+p));
        report.Add(storage.Status);
        Event(1113,caller,$"Drain review. Sources {sources.Length}, remaining {remaining}, bytes {bytes}, other folders {other}.");
        return new(known,Lines(report));
    }
}

sealed partial class Connections
{
    readonly CheckedListBox drainList=new(){Width=780,Height=145,CheckOnClick=true,HorizontalScrollbar=true};
    readonly TextBox drainReport=new(){Width=780,Height=160,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Both,WordWrap=false};
    readonly ComboBox finish=new(){Width=760,DropDownStyle=ComboBoxStyle.DropDownList};
    void AddDrain()
    {
        var page=Page("Migration");
        Heading(page,"1   Choose sources","Select one or more trusted locations reported by hosts. Add optional paths on SMB sources. The other mapped ANF locations receive profiles in priority order.");
        page.Controls.Add(drainList);
        Heading(page,"After the migration","Two protected scans must find all sources empty. Unknown files, retained originals, pending snapshots or missing host reports delay removal. Keep sign-ins blocked until every host confirms the new list. Shares remain intact.");
        finish.Items.AddRange(["Keep empty sources last for review","Remove cleared paths and stop storage writes • hold the final order","Remove cleared paths and continue balancing profiles • turn off Azure scaling"]);
        finish.SelectedIndex=(int)state.Settings.Finish;
        page.Controls.Add(finish);
        Row(page,("Refresh locations",()=>Sources("sources")),("Analyze / progress",()=>DrainAction("drain-preview")),("Save migration draft",()=>DrainAction("drain-save")));
        page.Controls.Add(drainReport);
        Heading(page,"2   Review and activate","Saving keeps writes off. For live use, review Settings, choose a window and confirm external sign-in protection. Accept only after the order and scope are correct. Export a live kit and confirm host receipts. Pause stops controller automation at the next safe boundary.");
        Row(page,("Enable production controls",ProductionControls),("Prepare private folders",()=>DrainAction("drain-vaults")),("Pause controller",()=>DrainAction("drain-pause")),("Clear draft",()=>DrainAction("drain-clear")));
    }
    async Task DrainAction(string command)
    {
        var paths=drainList.CheckedItems.Cast<string>().ToArray();
        if(command=="drain-preview" || command=="drain-save")
        {
            if(paths.Length==0)throw new InvalidOperationException("Check a source first.");
            if(!Confirm((command=="drain-save"?"Check and save these trusted sources as a draft? This disables storage writes. "+finish.Text:"Inspect these trusted SMB shares under the service identity? No files will be changed.")+Environment.NewLine+string.Join(Environment.NewLine,paths)))return;
        }
        else if(command=="drain-vaults")
        {
            if(!Confirm("Create missing private .anf-balancer folders on all saved source and destination shares? Existing folder permissions are preserved." + Environment.NewLine + string.Join(Environment.NewLine,state.Settings.Ordered(state.Settings.Mappings().Values.Select(v=>v.Path)))))return;
        }
        else if(!Confirm(command=="drain-pause"?"Pause all controller automation?":"Clear this draft and disable storage writes?")) return;
        await Sources(command,JsonSerializer.Serialize(paths));
        drainReport.Text=notes.Text;
        state=await refresh();
        ShowScope();
        if(command is "drain-clear" or "drain-save"){finish.SelectedIndex=(int)state.Settings.Finish;await Sources("sources");}
    }
    async Task ProductionControls()
    {
        state=await refresh();
        if(!state.HostConfig.StartsWith("Local discovery only",StringComparison.Ordinal))throw new InvalidOperationException("Production controls already available. Review Settings in the main console.");
        if(state.Pilot==null || !LabScope.Safe(state.Settings))throw new InvalidOperationException("Prepare HTTPS and save a read-only draft first.");
        if(!Confirm("Remove the local discovery installation lock and restart the service? The discovery deadline, disabled writes and separate plan acceptance remain in force. This enables production controls for all modules."))return;
        await Unlock(state);
        state=await refresh();
        notes.Text="Production controls enabled. Storage writes remain disabled.";
    }
    internal static async Task Unlock(Snapshot state)
    {
        if(state.Pilot==null || !LabScope.Safe(state.Settings))throw new InvalidOperationException("Prepare HTTPS and a read-only plan first.");
        var file=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"ANF Balancer","service.json");
        var boot=JsonSerializer.Deserialize<Bootstrap>(File.ReadAllText(file))!;
        if(!boot.LocalDiscovery || boot.Endpoint!=state.Pilot.Endpoint) throw new InvalidOperationException("Installation changed.");
        var suffix=Guid.NewGuid().ToString("N");
        var temp=file+"."+suffix;
        var backup=temp+".backup";
        File.WriteAllText(temp,JsonSerializer.Serialize(boot with {LocalDiscovery=false}));
        Audit(1114,"Operator requested production controls. Plan approval and deadline retained.");
        await Task.Run(()=>{
            using var service=new ServiceController("AnfBalancer");
            var limit=TimeSpan.FromSeconds(60);
            service.Stop();
            service.WaitForStatus(ServiceControllerStatus.Stopped,limit);
            try{
                File.Replace(temp,file,backup);
                service.Start();
                service.WaitForStatus(ServiceControllerStatus.Running,limit);
            } catch {
                service.Refresh();
                if(service.Status==ServiceControllerStatus.Stopped){
                    if(File.Exists(backup))File.Replace(backup,file,temp);
                    service.Start();
                }
                throw;
            }
        });

    }
}
