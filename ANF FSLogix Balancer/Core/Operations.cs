using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace Balancer;

public enum ScheduleMode { Scheduled, Opportunistic, PreferScheduled, PreferOpportunistic }
public enum Change { Quota, Rate, Pool, Create, Transfer, Retire }
public record Disk(string Id, string Uuid, double GiB, double MiBs, bool Eligible, bool Basic);
public record Capacity(string Id, string Uuid, string Region, PoolTarget Target, double AvailableRate,
    Disk[] Disks, bool Valid, bool Transferable, PriceBook? Prices = null)
{
    public string Account => Id[..Id.LastIndexOf("/capacityPools/", StringComparison.OrdinalIgnoreCase)];
    [System.Text.Json.Serialization.JsonIgnore] public string Stamp => ActionPlan.Hash(new { Id, Uuid, Region, Target, AvailableRate, Disks, Valid, Transferable });
    public double FreeGiB => Target.TiB * 1024d - Disks.Sum(v => v.GiB);
    public double FreeRate => AvailableRate - Disks.Sum(v => v.MiBs);
}
public record ActionPlan(Change Kind, string Pool, string Id, string Uuid, string Prior, double Value = 0,
    PoolTarget? Target = null, string? Destination = null, string? DestinationUuid = null, string? DestinationStamp = null,
    string? Owner = null)
{
    public static string Hash<T>(T item) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(item)));
    public string Key() => Hash(this);
    public string Label() => $"{Kind} | {Id} | {Target?.ToString() ?? Value.ToString()} {Destination}";
}
public record Transition(string Pool, string SourceUuid, string Destination, string? TargetUuid, string[] Disks,
    string Owner, DateTimeOffset Started, bool Used = false, bool Failed = false);
public record Deferred(string Key, DateTimeOffset Since, DateTimeOffset Seen);
public static class Operations
{
    public static bool TransferTier(Tier tier) => tier is Tier.Standard or Tier.Premium or Tier.Ultra;
    public static bool CanTransfer(Options o, Tier source, Tier target) =>
        TransferTier(source) && TransferTier(target) && o.AllowedTiers.Contains(target);

    // Every source has an in-place comparison, even if it is excluded as a transfer destination.
    public static Tier[] PriceTiers(Options o, Tier source) =>
        o.AllowedTiers.Where(t => CanTransfer(o, source, t)).Prepend(source).Distinct().ToArray();

    public static bool NeedsPriceCheck(ActionPlan job, Capacity source, bool manualGrowth) =>
        job.Kind is Change.Transfer or Change.Create ||
        job.Kind == Change.Pool && !manualGrowth && (job.Target!.TiB > source.Target.TiB || job.Target.MiBs > source.Target.MiBs);

    public static bool Budget(Options o, Capacity[] world, PoolTarget next, string? replace = null) =>
        next.TiB <= o.MaximumPoolTiB && next.MiBs <= o.MaximumPoolMiBs &&
        Scaling.Allows(world.Where(p => p.Id != replace).Select(p => p.Target).Append(next),
            new(o.MaxTotalTiB, o.MaxFlexibleMiBs, o.MaxPoolCount));

    static PoolTarget Floor(Options o, Capacity pool, Tier tier, Disk[] disks) =>
        Scaling.Minimum(tier, disks.Select(x => new Allocation(x.GiB / 1024, x.MiBs)), disks.Any(v => v.Basic),
            new(o.ReserveGiB / 1024d, o.ReserveMiBs));

    public static bool CanAuto(Options o, ActionPlan action, Capacity pool) => o.EnableStorageWrites && action.Kind switch
    {
        Change.Quota => o.Capacity == Mode.Automatic,
        Change.Rate => o.Throughput == Mode.Automatic,
        Change.Pool => action.Target?.Tier == pool.Target.Tier && o.ResizePools && (o.AllowPaidGrowth ||
            action.Target!.TiB <= pool.Target.TiB && action.Target.MiBs <= pool.Target.MiBs),
        Change.Transfer => o.OptimizePools && TransferTier(pool.Target.Tier),
        Change.Create => o.OptimizePools && o.CreatePools && o.AllowPaidGrowth && action.Target != null && CanTransfer(o, pool.Target.Tier, action.Target.Tier),
        Change.Retire => o.OptimizePools && (action.Owner != null || o.RetirementApprovals.Contains(pool.Uuid)),
        _ => false
    };

    public static double Forecast(Volume v)
    {
        var daily = v.History.Where(s => s.DailyUsedGiB.HasValue).OrderBy(s => s.Day).TakeLast(8).ToArray();
        if (daily.Length < 2) return v.UsedGiB;
        double growth = Math.Max(0, (daily[^1].DailyUsedGiB!.Value - daily[0].DailyUsedGiB!.Value) /
            Math.Max(1, daily[^1].Day.DayNumber - daily[0].Day.DayNumber));
        return Math.Max(v.UsedGiB + growth, daily.Max(s => s.DailyUsedGiB!.Value));
    }
    public static ActionPlan? Resize(Options o, Capacity[] world, Volume[] managed, Func<ActionPlan, bool> sustained)
    {
        if (world.Any(p => !p.Valid)) return null;
        ActionPlan? down = null;
        foreach (var p in world)
        {
            var desired = p.Disks.ToArray();
            for (int i = 0; i < desired.Length; i++)
            {
                var disk = desired[i];
                var v = managed.SingleOrDefault(v => v.Id.Equals(disk.Id, StringComparison.OrdinalIgnoreCase));
                if (v == null || !disk.Eligible || !v.Verified || v.Excluded) continue;
                var pressure = Planner.Measure(v, o.Mappings()[v.Id].Target, o.Percentile);
                bool complete = pressure.Days >= o.Timing().HistoryDays;
                var quota = Math.Max(o.MinimumVolumeGiB, Math.Ceiling(Forecast(v) * 100 / o.CapacityTargetPercent));
                var rate = Math.Max(o.MinimumVolumeMiBs, Math.Ceiling(pressure.Typical * 100 / o.ThroughputTargetPercent));
                foreach (var kind in new[] { Change.Quota, Change.Rate })
                {
                    bool space = kind == Change.Quota;
                    if ((space ? o.Capacity : o.Throughput) != Mode.Automatic) continue;
                    var limit = space ? o.MaximumVolumeGiB : o.MaximumVolumeMiBs;
                    var old = space ? disk.GiB : disk.MiBs;
                    var raw = space ? quota : rate;
                    if (limit <= 0 || raw > limit || old > limit || !double.IsFinite(raw) || Math.Abs(old - raw) < old * .05) continue;
                    var op = new ActionPlan(kind, p.Id, disk.Id, disk.Uuid, p.Stamp, raw);
                    if (raw < old)
                    {
                        if (p.Transferable && o.AllowReductions && complete && raw <= old * .8 && (space || raw >= pressure.Max) && sustained(op)) down ??= op;
                        continue;
                    }
                    if (raw - old <= (space ? p.FreeGiB - o.ReserveGiB : p.FreeRate - o.ReserveMiBs)) return op;
                    desired[i] = space ? desired[i] with { GiB = raw } : desired[i] with { MiBs = raw };
                }
            }
            if (!o.ResizePools || !p.Transferable || p.Disks.Length == 0) continue;
            var floor = Floor(o, p, p.Target.Tier, desired);
            bool growth = floor.TiB > p.Target.TiB || floor.MiBs > p.Target.MiBs;
            if (growth) floor = floor with { TiB = Math.Max(floor.TiB, p.Target.TiB), MiBs = Math.Max(floor.MiBs, p.Target.MiBs) };
            if (floor == p.Target || !Budget(o, world, floor, p.Id)) continue;
            var change = new ActionPlan(Change.Pool, p.Id, p.Id, p.Uuid, p.Stamp, Target: floor);
            if (growth) return change;
            if (o.AllowReductions && sustained(change)) down ??= change;
        }
        return down;
    }

    public static ActionPlan? Optimize(Options o, Capacity[] world, Transition? tr, DateTimeOffset now)
    {
        if (!o.OptimizePools || world.Any(p => !p.Valid)) return null;
        if (tr != null)
        {
            var src = world.SingleOrDefault(p => p.Id == tr.Pool && p.Uuid == tr.SourceUuid);
            var dest = world.SingleOrDefault(p => p.Id == tr.Destination && p.Uuid == tr.TargetUuid);
            if (src == null || dest == null || !src.Transferable || !dest.Transferable || src.Account != dest.Account || src.Region != dest.Region ||
                !TransferTier(src.Target.Tier) || !TransferTier(dest.Target.Tier)) return null;
            if (tr.Failed)
            {
                if (!tr.Used && tr.Owner != "" && dest.Disks.Length == 0 && now >= tr.Started.AddHours(o.UnusedPoolHours))
                    return new(Change.Retire, dest.Id, dest.Id, dest.Uuid, dest.Stamp, Owner: tr.Owner);
                return null;
            }
            var disk = src.Disks.FirstOrDefault(d => tr.Disks.Contains(d.Uuid));
            if (disk == null) return src.Disks.Length == 0 && o.RetirementApprovals.Contains(src.Uuid)
                ? new(Change.Retire, src.Id, src.Id, src.Uuid, src.Stamp) : null;
            if (src.Prices?.Usable(o, now) != true || src.Prices.Region != src.Region ||
                !disk.Eligible || dest.FreeGiB < disk.GiB + o.ReserveGiB || dest.FreeRate < disk.MiBs + o.ReserveMiBs ||
                !CanTransfer(o, src.Target.Tier, dest.Target.Tier) || !Budget(o, world, dest.Target, dest.Id) ||
                dest.Disks.Any(d => d.Id.Split('/').Last().Equals(disk.Id.Split('/').Last(), StringComparison.OrdinalIgnoreCase))) return null;
            return new(Change.Transfer, src.Id, disk.Id, disk.Uuid, src.Stamp, Destination: dest.Id, DestinationUuid: dest.Uuid, DestinationStamp: dest.Stamp);
        }
        foreach (var p in world)
        {
            if (!p.Transferable || p.Prices is not { } book || !book.Usable(o, now) || book.Region != p.Region || !TransferTier(p.Target.Tier)) continue;
            var selected = p.Disks.Where(x => x.Eligible).ToArray();
            var rest = p.Disks.Except(selected).ToArray();
            if (selected.Length == 0 || (rest.Length == 0 && !o.StartBeforeRetirementApproval && !o.RetirementApprovals.Contains(p.Uuid))) continue;
            var before = book.Hourly(p.Target);
            var remainder = rest.Length == 0 ? 0m : book.Hourly(o.ResizePools && o.AllowReductions ? Floor(o, p, p.Target.Tier, rest) : p.Target);
            if (before is not > 0 || remainder == null) continue;
            foreach (var dest in world.Where(d => d.Id != p.Id && d.Disks.Length > 0 && !o.RetirementApprovals.Contains(d.Uuid) && d.Account == p.Account && d.Transferable && d.Region == p.Region &&
                CanTransfer(o, p.Target.Tier, d.Target.Tier)))
            {
                if (dest.FreeGiB < selected.Sum(v => v.GiB) + o.ReserveGiB || dest.FreeRate < selected.Sum(v => v.MiBs) + o.ReserveMiBs ||
                   !Budget(o, world, dest.Target, dest.Id) || remainder >= before ||
                   selected.Any(x => dest.Disks.Any(y => string.Equals(x.Id.Split('/').Last(), y.Id.Split('/').Last(), StringComparison.OrdinalIgnoreCase)))) continue;
                return new(Change.Transfer, p.Id, selected[0].Id, selected[0].Uuid, p.Stamp, Destination: dest.Id, DestinationUuid: dest.Uuid, DestinationStamp: dest.Stamp);
            }
            if (!o.CreatePools) continue;
            var best = o.AllowedTiers.Where(t => CanTransfer(o, p.Target.Tier, t) && t != p.Target.Tier)
                .Select(t => Floor(o, p, t, selected)).Where(t => Budget(o, world, t))
                .Where(t => book.Hourly(t) is > 0 && book.Hourly(t) + remainder < before)
                .OrderBy(t => book.Hourly(t)).FirstOrDefault();
            if (best == null) continue;
            var owner = ActionPlan.Hash(new { p.Uuid, p.Stamp, best })[..20].ToLowerInvariant();
            var id = p.Account + "/capacityPools/anfbal-" + owner;
            if (!world.Any(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                return new(Change.Create, p.Id, id, p.Uuid, p.Stamp, Target: best, Destination: id, Owner: owner);
        }
        return null;
    }
}
public record PendingOperation(ActionPlan Job, string Revision, DateTimeOffset Started, Transition? Sequence);
public record Bindings(Dictionary<string, string> Volumes, Dictionary<string, string> Added, string[] Retired)
{
    public static Bindings Empty => new(new(), new(), []);
    public Options Resolve(Options source)
    {
        var o = JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(source))!;
        var pools = o.Pools.ToList();
        var remap = new Dictionary<string, string>(Volumes, StringComparer.OrdinalIgnoreCase);
        o.ExcludedVolumeIds = o.ExcludedVolumeIds.Select(x => remap.GetValueOrDefault(x, x)).ToArray();
        o.Paths = o.Paths.Select(line =>
        {
            var parts = line.Split('|', StringSplitOptions.TrimEntries);
            var key = parts[0];
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var lookup = new Dictionary<string, string>(Volumes, StringComparer.OrdinalIgnoreCase);
            while (lookup.TryGetValue(key, out var target))
            {
                if (!seen.Add(key)) throw new InvalidDataException();
                key = target;
            }
            parts[0] = key;
            pools.Add(key[..key.LastIndexOf("/volumes/", StringComparison.OrdinalIgnoreCase)]);
            return string.Join("|", parts);
        }).ToArray();
        o.Pools = pools.Concat(Added.Keys).Except(Retired, StringComparer.OrdinalIgnoreCase).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return o;
    }
    public Bindings Complete(ActionPlan job, string uuid)
    {
        var added = new Dictionary<string, string>(Added, StringComparer.OrdinalIgnoreCase);
        var links = new Dictionary<string, string>(Volumes, StringComparer.OrdinalIgnoreCase);
        var retired = Retired.ToList();
        if (job.Kind == Change.Create) added[job.Id] = uuid;
        if (job.Kind == Change.Retire) { added.Remove(job.Id); retired.Add(job.Id); }
        if (job.Kind == Change.Transfer)
        {
            var target = job.Destination + "/volumes/" + job.Id.Split('/').Last();
            foreach (string key in links.Where(p => p.Value.Equals(job.Id, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToList())
                if (key.Equals(target, StringComparison.OrdinalIgnoreCase)) links.Remove(key); else links[key] = target;
            links[job.Id] = target;
        }
        return new(links, added, retired.ToArray());
    }
}
public static class Admission
{
    public static bool Active(Options o, Activation activation, DateTimeOffset now) =>
        o.EnableStorageWrites && activation.Mode(now, o.Version()) == "Active";
    public static bool WindowOpen(Options o, DateTimeOffset now, int duration)
    {
        if (o.Schedule == ScheduleMode.Opportunistic) return true;
        var window = o.Window();
        bool open = duration < 86400 && window.Contains(now) && window.Contains(now.AddSeconds(duration)) &&
            Enumerable.Range(1, duration / 60).All(m => window.Contains(now.AddMinutes(m)));
        return open || o.Schedule is ScheduleMode.PreferOpportunistic or ScheduleMode.PreferScheduled;
    }
    public static bool PlacementReady(Options o, int hosts, int verified, IEnumerable<Issue> issues) =>
        o.Placement == Mode.Automatic && hosts > 0 && verified == hosts && !issues.Any(i => i.Id is >= 4201 and <= 4404 and not (4313 or 4317 or 4318));
}
