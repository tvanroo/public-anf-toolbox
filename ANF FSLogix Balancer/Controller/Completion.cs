using System.Security.Cryptography.X509Certificates;
namespace Balancer;

sealed partial class Engine
{
    (string Version,long Revision,DateTimeOffset At)? emptyScan;
    async Task CheckCompletion(Settings snapshot, Options o, Inventory data, bool sync, int verified, Func<bool> authorized,CancellationToken ct)
    {
        var first=emptyScan;
        emptyScan=null;
        var now=DateTimeOffset.UtcNow;
        if(o.Finish==MigrationFinish.Hold || !sync || !authorized() || !o.BalanceProfiles ||
           !o.ExternalProtectionConfirmed || storage.Busy || data.Sessions!=0 || data.Offline.Length!=0 ||
           verified==0 || verified!=o.Computers.Length || data.Checked<now.AddMinutes(-10) ||
           !Admission.WindowOpen(o,now,120)) return;
        Published prior;
        lock(gate)
        {
            if(!deliveryReady || published==null || !VerifyCurrent(o))return;
            prior=published;
        }
        if(!await azure.Drained(o,ct))return;
        var mapped=o.Mappings().Values.Select(m=>m.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach(var path in o.Sources())
        {
            ct.ThrowIfCancellationRequested();
            if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))throw new IOException("Check source root");
            var vault=WindowsFiles.Vault(path);
            if(Directory.EnumerateFileSystemEntries(vault).Any() ||
                new DirectoryInfo(path).EnumerateFileSystemInfos().Any(f=>!Drain.Infrastructure(f.Name,f.Attributes,mapped.Contains(path))))
                return;
        }
        var version=o.Version();
        if(first is not {} check || check.Version!=version || check.Revision!=prior.List.Revision ||
            now-check.At>TimeSpan.FromMinutes(12))
        {
            emptyScan=(version,prior.List.Revision,now);
            Event(1115,o.Scope,"Sources empty. Waiting for a second protected scan before removing paths.");
            return;
        }
        if(now-check.At<TimeSpan.FromMinutes(1)){emptyScan=first;return;}
        if(!await azure.Drained(o,ct))return;
        lock(gate)
        {
            now=DateTimeOffset.UtcNow;
            if(!authorized() || published!=prior || !deliveryReady || storage.Busy || data.Checked<now.AddMinutes(-10) ||
               !Admission.WindowOpen(o,now,120))return;
            var hostsNow=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CheckHosts(data,snapshot.Options,[],now,hostsNow);
            if(hostsNow.Count!=o.Computers.Length)return;
            var (plan,list)=Migration.Complete(snapshot.Options,prior.List,now);
            using var cert=Certificate();
            using var key=cert.GetRSAPrivateKey()??throw new InvalidOperationException();
            var signed=list.Sign(key);
            Publication.Verify(signed,publicKey,o.Scope,list.Paths,0,"");
            var next=new Settings(plan,snapshot.Activation with { Accepted=plan.Version() });
            var pub=new Published(list,signed,plan.Computers);
            var rank=ranking with { Order=list.Paths,Candidate=[],Count=0,Changed=DateOnly.FromDateTime(now.UtcDateTime) };
            db.Save(("settings",next),("publication",pub),("ranking",rank));
            config=next; published=pub; ranking=rank; deliveryReady=false; inventory=null;
            if(scan.CurrentCount==0)scan.Release();
            Record(1116,o.Scope,$"Migration complete. Removed {string.Join(", ",list.Retired!)} from order v{list.Revision}. Continue profile balancing = {plan.BalanceProfiles}. Verify all host receipts before restoring access.");
        }
    }
}
