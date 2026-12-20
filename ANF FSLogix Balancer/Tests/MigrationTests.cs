using Balancer;
using System.Security.Cryptography;
using System.Text.Json;

static class MigrationTests
{
    public static void Run(string pool,DateTimeOffset now,Action<bool,string> check,Action<Action,string> reject)
    {
        string fast=@"\\lab\new",old=@"\\lab\old",external=@"\\files\retire";
        var o=new Options{Pools=[pool],HostPools=[pool.Split("/providers/")[0]+"/providers/Microsoft.DesktopVirtualization/hostPools/test"],
            Computers=[@"LAB\host$"],Paths=[pool+"/volumes/new|"+fast,pool+"/volumes/old|"+old],
            DrainSources=[external,old],Placement=Mode.Automatic,Schedule=ScheduleMode.Opportunistic,
            EnableStorageWrites=true,BalanceProfiles=true,ExternalProtectionConfirmed=true};
        o.Validate();
        var current=new Publication(o.Scope,9,[fast,old,external],now);
        reject(()=>Migration.Complete(o,current,now),"legacy migration holds for review");
        check(!JsonSerializer.Serialize(o).Contains("Finish"),"draft version compatibility");
        o.Finish=MigrationFinish.StopCopies;
        reject(()=>Migration.Complete(o,current with{Paths=[old,fast,external]},now),"sources must be last");
        reject(()=>Migration.Complete(o,current with{Paths=[fast,old]},now),"missing source");
        var (plan,list)=Migration.Complete(o,current,now);
        check(plan.HoldFinalOrder && !plan.EnableStorageWrites && !plan.BalanceProfiles && plan.Placement==Mode.Automatic,"stop writes but deliver order");
        check(plan.Paths.Length==1 && plan.ExcludedVolumeIds.Contains(pool+"/volumes/old") && plan.Sources().Length==0,"exclude empty managed source");
        check(o.Paths.Length==2 && o.Sources().Length==2,"original unchanged");
        using var key=RSA.Create(2048);
        var verified=Publication.Verify(list.Sign(key),Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),o.Scope,[fast],9,Publication.Digest(current.Paths));
        string[] actual=current.Paths;
        var receipt=Sync.Apply(verified,()=>actual,x=>actual=x,now);
        check(receipt.Result=="repaired" && actual.SequenceEqual([fast]),"authorized signed retirement");
        check(Sync.Apply(verified,()=>actual,_=>throw new Exception(),now).Result=="verified","repeat readback");
        reject(()=>Sync.Apply(verified,()=>[old,fast,external],_=>{},now),"order drift blocks removal");
        reject(()=>Sync.Apply(verified,()=>[fast,old,external,@"\\extra\path"],_=>{},now),"protect unrelated paths");
        reject(()=>(list with {Retired=[old]}).Validate(o.Scope,[fast],0,""),"incomplete retirement evidence");
        o.Finish=MigrationFinish.ContinueBalancing;
        var follow=Migration.Complete(o,current,now).Plan;
        check(follow.EnableStorageWrites && follow.BalanceProfiles && !follow.OptimizePools && follow.Capacity==Mode.Recommend,"continue profile balancing only");
    }
}
