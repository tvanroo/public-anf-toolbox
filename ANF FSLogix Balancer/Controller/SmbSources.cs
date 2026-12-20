using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace Balancer;

record SourceResult(string[] Paths,string Detail,SourceInventory? Inventory=null);

sealed partial class Engine
{
    static string InventoryKey(Options o,string account)=>"locations/"+o.Scope+"/"+account.ToUpperInvariant();
    void ObserveSources(Options o,string account,string? header,string? digest)
    {
        var paths=LocationReport.Unpack(header);
        if(digest!=null && Publication.Digest(paths)!=digest) paths=[];
        var key=InventoryKey(o,account);
        var now=DateTimeOffset.UtcNow;
        var last=db.Read<ObservedLocations>(key);
        if(last!=null && now-last.At<TimeSpan.FromMinutes(1) && last.Paths.SequenceEqual(paths))return;
        db.Save((key,new ObservedLocations(now,paths)));
    }

    static string ProbeSource(string path)
    {
        var root=new DirectoryInfo(path);
        static void Check(FileSystemInfo item)
        {
            if((item.Attributes & FileAttributes.ReparsePoint)!=0)
                throw new InvalidDataException("Review the linked folder or file. Use a direct SMB path.");
        }
        Check(root);
        _=root.GetAccessControl();
        var busy=false;
        foreach(var folder in root.EnumerateDirectories().Take(20))
        {
            if(folder.Name.StartsWith('.')) continue;
            Check(folder);
            var disk=folder.EnumerateFiles().FirstOrDefault(f=>Path.GetExtension(f.Name).ToLowerInvariant() is ".vhd" or ".vhdx");
            if(disk==null)continue;
            Check(disk);
            _=folder.GetAccessControl(AccessControlSections.All);
            _=disk.GetAccessControl(AccessControlSections.All);
            try {
                using var stream=File.Open(disk.FullName,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                if(stream.ReadByte()<0)throw new InvalidDataException("Sample container is empty. Review the share.");
            } catch(IOException e) when((e.HResult&65535) is 32 or 33){busy=true;continue;}
            return "Root listing and sample container read passed, including owner, group and ACLs. Other profiles and switch rights remain unverified.";
        }
        if(busy)return "Root and ACL read passed. Sample files are busy. Recheck after sign-out.";
        return "Root listing and ACL read passed. No sample VHD or VHDX found in the first 20 folders. Profile and switch rights remain unverified.";
    }

    async Task<SourceResult> SourceRequest(Request req,string caller,CancellationToken ct)
    {
        var snapshot=Respond(new Request("read"),caller);
        var key="smb-sources/"+snapshot.Settings.Scope;
        var paths=db.Read<string[]>(key)??[];
        if(req.Command=="sources")
        {
            var o=snapshot.Settings;
            var inventory=SourceInventory.Collect(o,DateTimeOffset.UtcNow,host=>db.Read<ObservedLocations>(InventoryKey(o,host)));
            var message=o.Computers.Length==0 ? "Select approved hosts in Group Policy and Intune." :
                $"Current location reports from {o.Computers.Length-inventory.Missing.Length} of {o.Computers.Length} approved hosts.";
            if(inventory.Missing.Length>0) message+=" Run the updated helper and refresh. Missing, stale or unsupported reports from "+string.Join(", ",inventory.Missing);
            return new(paths,message,inventory);
        }
        if(req.Expected!=snapshot.Version) throw new InvalidOperationException("Refresh settings before editing sources.");
        if(req.Command=="source-remove")
        {
            if(snapshot.Settings.IsSource(req.Offer)) throw new InvalidOperationException("Clear the drain before removing this registration.");
            var keep=paths.Where(p=>!p.Equals(req.Offer,StringComparison.OrdinalIgnoreCase)).ToArray();
            if(keep.Length==paths.Length)throw new InvalidOperationException("Select a registered source.");
            db.Save((key,keep));
            Event(1112,caller,"Removed SMB registration "+req.Offer);
            return new(keep,"Removed registration only. Files and host paths are unchanged.");
        }
        var path=SmbSource.Validate(req.Offer,paths,snapshot.Settings.Mappings().Values.Select(m=>m.Path));
        var who=WindowsIdentity.GetCurrent().Name;
        string result;
        try { result=await Task.Run(()=>ProbeSource(path),ct).WaitAsync(TimeSpan.FromSeconds(20),ct); }
        catch(Exception e) when(!ct.IsCancellationRequested)
        {
            var reason=e switch {
                UnauthorizedAccessException=>"Check share permissions and file ACLs, including audit access.",
                IOException when (e.HResult&65535) is 32 or 33=>"A sample container is busy. Retry after sign-out.",
                TimeoutException=>"SMB timed out. Check DNS, routing and TCP 445.",
                InvalidDataException=>e.Message,
                _=>"Check DNS, TCP 445, share name, domain trust and file permissions."
            };
            var failure=$"{who} could not verify {path}. {reason} (0x{e.HResult:X8}) Registration unchanged.";
            Event(4216,caller,failure);
            return new(paths,failure);
        }
        ct.ThrowIfCancellationRequested();
        var updated=paths.Append(path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        db.Save((key,updated));
        Event(1112,caller,$"{who} checked {path}. {result}");
        return new(updated,$"Registered {path} using {who}. {result}");
    }
}

sealed partial class Connections
{
    readonly TextBox sourcePath=new(){Width=770,PlaceholderText=@"\\server.example.com\profiles"};
    readonly ListBox sourceList=new(){Width=770,Height=145,HorizontalScrollbar=true};
    readonly ListBox observed=new(){Width=770,Height=110,HorizontalScrollbar=true};
    void AddSources()
    {
        var page=Page("SMB sources");
        Heading(page,"1   Choose a location reported by session hosts","Select an existing VHDLocations path below. Only fresh reports from approved hosts appear. To add an unreported source, type a trusted UNC path instead.");
        page.Controls.Add(observed);
        observed.SelectedIndexChanged+=(_,_)=>{
            if(observed.SelectedItem is not SourceChoice choice)return;
            sourceList.ClearSelected();
            sourcePath.Text=choice.Path;
            notes.Text=choice.Path+Environment.NewLine+string.Join(", ",choice.Hosts);
        };
        page.Controls.Add(sourcePath);
        Row(page,("Check and save",()=>Sources("source-save")),("Refresh from hosts",()=>Sources("sources")),("Remove registration",()=>Sources("source-remove")));
        Heading(page,"2   Registered sources","The service checks access before saving. Registration does not start a drain or change host settings. Select a saved entry to retest.");
        sourceList.Height=75;
        page.Controls.Add(sourceList);
        sourceList.SelectedIndexChanged+=(_,_)=>{if(sourceList.SelectedItem is string p){observed.ClearSelected();sourcePath.Text=p;}};
        Heading(page,"3   Permissions","Allow the service account SMB share read, folder traversal, listing, file reads, and reading ownership, permissions and audit entries. Before switching, separately test share change, rename, move to private holding and cleanup rights on disposable data. This check makes no writes.");
    }
    async Task Sources(string command,string? payload=null)
    {
        var path=payload??sourcePath.Text.Trim();
        if(command=="source-remove" && (sourceList.SelectedItem is not string selected || selected!=path ||
            !Confirm("Remove this registration only? Files and VHDLocations will stay unchanged.")))return;
        if(command=="source-save" && !Confirm($"Check {path} using the controller domain account and save if readable? Continue only for a trusted SMB server."))return;
        var result=await AdminClient.Call<SourceResult>(new Request(command,state.Version,Offer:path,Finish:(MigrationFinish)finish.SelectedIndex),65);
        if(result.Inventory is {} inventory)
        {
            drainList.Items.Clear();
            foreach(var choice in inventory.Choices.Select(c=>c.Path).Concat(result.Paths).Concat(state.Settings.Sources()).Distinct(StringComparer.OrdinalIgnoreCase))
                drainList.Items.Add(choice,state.Settings.IsSource(choice));
            observed.Items.Clear();
            observed.Items.AddRange(inventory.Choices);
            sourcePath.Clear();
        }
        sourceList.Items.Clear();
        sourceList.Items.AddRange(result.Paths);
        if(command=="source-save")
            foreach(var added in result.Paths)
                if(!drainList.Items.Cast<string>().Contains(added,StringComparer.OrdinalIgnoreCase))drainList.Items.Add(added);
        notes.Text=result.Detail;
        if(command=="source-remove")sourcePath.Clear();
    }
}
