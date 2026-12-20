namespace Balancer;

public enum MigrationFinish { Hold, StopCopies, ContinueBalancing }

public static class Drain
{
    static readonly StringComparer Eq=StringComparer.OrdinalIgnoreCase;
    public static string[] Sources(this Options o)=>o.DrainSources??[];
    public static bool IsSource(this Options o,string path)=>o.Sources().Contains(path,Eq);
    public static string[] Ordered(this Options o,IEnumerable<string> ranked)
    {
        var list=ranked.ToArray();
        return list.Where(p=>!o.IsSource(p)).Concat(list.Where(o.IsSource))
            .Concat(o.Sources().Except(list,Eq)).Distinct(Eq).ToArray();
    }
    public static void Validate(Options o,string[] managed)
    {
        var sources=o.Sources();
        if(!Enum.IsDefined(o.Finish) || sources.Length==0 && o.Finish!=MigrationFinish.Hold)
            throw new InvalidDataException("Choose migration sources before setting a completion action.");
        if(sources.Length==0)return;
        if(sources.Length>512 || sources.Distinct(Eq).Count()!=sources.Length ||
            sources.Any(p=>SmbSource.Validate(p,sources,managed)!=p))throw new InvalidDataException("Check drain paths and remove duplicates.");
        if(!managed.Any(p=>!o.IsSource(p)))throw new InvalidDataException("Leave at least one active ANF destination.");
        if(o.BatchSnapshots && sources.Except(managed,Eq).Any()) throw new InvalidDataException("ANF snapshots require managed ANF sources. Protect external SMB data separately.");
        if(o.Ordered(managed).Length>512 || o.Ordered(managed).Sum(p=>p.Length+1)>32000)
            throw new InvalidDataException("Combined VHDLocations exceeds the supported size.");
    }
    public static bool Infrastructure(string name,FileAttributes attrs,bool managed)=>
        name.Equals(".anf-balancer",StringComparison.OrdinalIgnoreCase) && attrs.HasFlag(FileAttributes.Directory) ||
        managed && name.Equals("~snapshot",StringComparison.OrdinalIgnoreCase) &&
        attrs.HasFlag(FileAttributes.Directory|FileAttributes.Hidden);

    public static bool Eligible(Options o,Volume v,Targets target,double score,long incoming,int count)=>
        !o.IsSource(v.Path) && v.Verified && !v.Excluded && score<100 && v.Profiles+count<target.Profiles &&
        incoming<=(v.QuotaGiB*o.CapacityTargetPercent/100-v.UsedGiB)*(1L<<30);
}

public static class Migration
{
    public static (Options Plan,Publication List) Complete(Options original, Publication current, DateTimeOffset now)
    {
        var o=System.Text.Json.JsonSerializer.Deserialize<Options>(System.Text.Json.JsonSerializer.Serialize(original))!;
        var keep=current.Paths.Where(p=>!o.IsSource(p)).ToArray();
        var remove=current.Paths.Where(o.IsSource).ToArray();
        var eq=StringComparer.OrdinalIgnoreCase;
        var map=o.Mappings();
        if(o.Finish==MigrationFinish.Hold || !o.EnableStorageWrites || !o.BalanceProfiles || !o.ExternalProtectionConfirmed ||
           current.Scope!=o.Scope || keep.Length==0 || remove.Length==0 ||
           !keep.Concat(remove).SequenceEqual(current.Paths,eq) ||
           !remove.ToHashSet(eq).SetEquals(o.Sources()) ||
           !keep.ToHashSet(eq).SetEquals(map.Where(m=>!o.ExcludedVolumeIds.Contains(m.Key,eq) && !o.IsSource(m.Value.Path)).Select(m=>m.Value.Path)))
            throw new InvalidOperationException("The published order must contain exactly the destinations followed by the selected sources.");
        o.ExcludedVolumeIds=o.ExcludedVolumeIds.Concat(map.Where(m=>o.IsSource(m.Value.Path)).Select(m=>m.Key)).Distinct(eq).ToArray();
        o.Paths=o.Paths.Where(line=>!o.IsSource(line.Split('|')[1].Trim())).ToArray();
        o.DrainSources=null;
        o.EnableStorageWrites=o.BalanceProfiles=o.Finish==MigrationFinish.ContinueBalancing;
        o.HoldFinalOrder=!o.BalanceProfiles;
        o.Finish=MigrationFinish.Hold;
        // A migration never grants a subsequent Azure resize or pool transfer.
        o.Capacity=o.Throughput=Mode.Recommend;
        o.ResizePools=o.OptimizePools=o.CreatePools=o.AllowPaidGrowth=o.AllowReductions=false;
        o.Validate();
        var list=new Publication(o.Scope,checked(current.Revision+1),keep,now)
            { PreviousOrder=Publication.Digest(current.Paths), Retired=remove };
        list.Validate(o.Scope,keep,0,"");
        return (o,list);
    }
}
