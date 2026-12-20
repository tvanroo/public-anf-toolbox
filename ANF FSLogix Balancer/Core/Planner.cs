namespace Balancer;

public enum Mode { Off, Recommend, Automatic }
public enum Sensitivity { Conservative, Standard, Responsive }
public record Timing(int HistoryDays, double Gap, int Reviews, int HoldDays)
{
    public static Timing For(Sensitivity preset) => preset switch
    {
        Sensitivity.Conservative => new(42, 15, 5, 14),
        Sensitivity.Responsive => new(14, 5, 2, 3),
        _ => new(28, 10, 3, 7)
    };
}
public record Targets(int Profiles, int Concurrent);
public record Sample(DateOnly Day, double Peak, int? Concurrent, double? DailyUsedGiB = null);
public record Volume(string Id, string Path, string Pool, double UsedGiB, double QuotaGiB, double MiBs,
    int Profiles, Sample[] History, bool Verified = true, bool Excluded = false);
public record Pressure(double Score, string Constraint, double Typical, double Max, int Days);
public record Ranking(string[] Order, string[] Candidate, int Count, DateOnly Reviewed, DateOnly? Changed)
{
    public static Ranking Empty => new([], [], 0, DateOnly.MinValue, null);
}

public static class Planner
{
    public static double Percentile(IEnumerable<double> values, int percentile = 90)
    {
        var sorted = values.Order().ToArray();
        if (sorted.Length == 0 || percentile < 1 || percentile > 100) throw new ArgumentOutOfRangeException();
        return sorted[(int)Math.Ceiling(sorted.Length * percentile / 100d) - 1];
    }
    public static Pressure Measure(Volume v, Targets target, int percentile = 90)
    {
        if (v.QuotaGiB <= 0 || v.MiBs <= 0 || v.UsedGiB < 0 || v.Profiles < 0 || target.Profiles < 1 || target.Concurrent < 1 ||
            v.History.Length == 0 || v.History.Any(x => x.Peak < 0 || !double.IsFinite(x.Peak)))
            throw new InvalidDataException("Incomplete volume evidence");
        var peak = Percentile(v.History.Select(s => s.Peak), percentile);
        var measures = new Dictionary<string, double>
        {
            ["Capacity"] = v.UsedGiB / v.QuotaGiB,
            ["Profile count"] = (double)v.Profiles / target.Profiles,
            ["Throughput"] = peak / v.MiBs
        };
        var concurrency = v.History.Where(s => s.Concurrent != null).Select(s => (double)s.Concurrent!.Value).ToList();
        if (concurrency.Count > 0) measures["Concurrent profiles"] = Percentile(concurrency, percentile) / target.Concurrent;
        var worst = measures.MaxBy(x => x.Value);
        return new(100 * worst.Value, worst.Key, peak, v.History.Max(x => x.Peak), v.History.Length);
    }

    public static Ranking Review(Ranking last, IReadOnlyDictionary<string, double> scores, Timing t, DateOnly day, bool complete)
    {
        if (scores.Count == 0 || scores.Values.Any(s => !double.IsFinite(s))) return last;
        // Missing inventory cannot silently remove a search path.
        if (last.Order.Any(p => !scores.ContainsKey(p))) return last;
        var ordered = last.Order.Concat(scores.Keys.Except(last.Order).OrderBy(p => scores[p])).ToArray();
        var proposed = ordered.ToArray();
        // Adjacent swaps retain the relative order of similar loads.
        for (int i = 1; i < proposed.Length; i++)
            for (int j = i; j > 0 && scores[proposed[j - 1]] - scores[proposed[j]] >= t.Gap; j--)
                (proposed[j], proposed[j - 1]) = (proposed[j - 1], proposed[j]);
        if (last.Order.Length == 0)
            return new(complete ? proposed : scores.Keys.ToArray(), [], 0, day, null);
        if (!complete) return new(ordered, [], 0, day, last.Changed);
        if (day <= last.Reviewed) return last with { Order = ordered };
        if (ordered.SequenceEqual(proposed)) return new(ordered, [], 0, day, last.Changed);
        int n = last.Candidate.SequenceEqual(proposed) && last.Reviewed.AddDays(1) == day ? last.Count + 1 : 1;
        return n >= t.Reviews && (last.Changed == null || day.DayNumber - last.Changed.Value.DayNumber >= t.HoldDays)
            ? new(proposed, [], 0, day, day) : new(ordered, proposed, n, day, last.Changed);
    }

    public static string? Destination(string source, Ranking ranking, Dictionary<string, double> pressure,
        Func<string, bool> fits) => ranking.Order.FirstOrDefault(dst => dst != source && pressure[dst] < pressure[source] && fits(dst));
}
public enum Tier { Standard, Premium, Ultra, Flexible }
public record Allocation(double TiB, double MiBs);
public record PoolLimit(int MaxTiB, int MaxFlexibleMiBs, int MaxPools);
public record PoolTarget(Tier Tier, int TiB, int MiBs);
public record PoolOption(PoolTarget Target, double? MonthlyRate, double Overlap, bool Eligible);
public record PoolEvidence(string CreatedUuid, string ActualUuid, bool CreatedHere, bool WasUsed, bool Dependencies,
    int? Volumes, bool Expired, bool InFlight, bool Adopted);
public record Resize(double? QuotaGiB, double? MiBs, string Reason);
public static class Scaling
{
    public static PoolTarget Minimum(Tier tier, IEnumerable<Allocation> volumes, bool basic, Allocation reserve)
    {
        var all = volumes.Append(reserve).ToArray();
        if (all.Any(x => x.TiB < 0 || x.MiBs < 0)) throw new ArgumentOutOfRangeException();
        var rate = tier switch { Tier.Standard => 16, Tier.Premium => 64, Tier.Ultra => 128, Tier.Flexible => 640, _ => throw new ArgumentOutOfRangeException() };
        var required = checked((int)Math.Ceiling(all.Sum(v => v.MiBs)));
        var size = checked((int)Math.Ceiling(Math.Max(Math.Max(basic ? 4 : 1, all.Sum(v => v.TiB)), (double)required / rate)));
        return new(tier, size, tier == Tier.Flexible ? Math.Max(128, required) : checked(rate * size));
    }
    public static bool BudgetVerified(double total, double reported, double sum) =>
        double.IsFinite(total) && double.IsFinite(sum) && total > 0 && reported >= 0 && sum >= 0 &&
        Math.Abs(reported - sum) < .01 && reported <= total && sum <= total;
    public static bool Allows(IEnumerable<PoolTarget> includingOverlap, PoolLimit limit)
    {
        var all = includingOverlap.ToList();
        return all.Count <= limit.MaxPools && all.Sum(p => p.TiB) <= limit.MaxTiB &&
            all.Where(p => p.Tier == Tier.Flexible).Sum(p => p.MiBs) <= limit.MaxFlexibleMiBs;
    }
    public static PoolOption? Cheapest(IEnumerable<PoolOption> options, Tier[] allowed) =>
        options.Where(p => p.Eligible && allowed.Contains(p.Target.Tier) && p.MonthlyRate > 0)
            .OrderBy(p => p.MonthlyRate).ThenBy(p => p.Overlap).FirstOrDefault();
    public static bool CanDelete(PoolEvidence p) => p.CreatedHere && !string.IsNullOrEmpty(p.CreatedUuid)
        && p.CreatedUuid == p.ActualUuid && !p.WasUsed && !p.Dependencies && !p.Adopted && !p.InFlight
        && p.Volumes == 0 && p.Expired;
    public static DateTimeOffset EarliestFlexibleDecrease(DateTimeOffset changed) => changed.AddHours(24);

    public static Resize Suggest(Volume v, Pressure pressure, double spareGiB, double spareMiBs, bool sustained,
                                  double quotaTarget = .8, double rateTarget = .8)
    {
        if (!v.Verified || v.Excluded || spareGiB < 0 || spareMiBs < 0 || quotaTarget is <= 0 or > 1 || rateTarget is <= 0 or > 1)
            return new(null, null, "Unverified pool or volume");
        double quota = Math.Max(50, Math.Ceiling(v.UsedGiB / quotaTarget));
        double rate = Math.Max(1, Math.Ceiling(pressure.Typical / rateTarget));
        bool capacity = quota > v.QuotaGiB + spareGiB, throughput = rate > v.MiBs + spareMiBs;
        double? Adjust(double wanted, double old, bool blocked) => blocked || Math.Abs(wanted - old) < old * .05 ||
            wanted < old && (!sustained || wanted > old * .8) ? null : wanted;
        return new(Adjust(quota, v.QuotaGiB, capacity), Adjust(rate, v.MiBs, throughput),
            capacity || throughput ? "Pool review required" : "Within current pool");
    }
}
