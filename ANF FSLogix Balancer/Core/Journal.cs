using Microsoft.Data.Sqlite;
using System.Text.Json;
namespace Balancer;

public sealed class Journal : IDisposable
{
    readonly SqliteConnection db;
    readonly object gate = new();
    public Journal(string file)
    {
        db = new(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA synchronous=FULL; CREATE TABLE IF NOT EXISTS state(k TEXT PRIMARY KEY,v TEXT NOT NULL);";
        cmd.ExecuteNonQuery();
    }

    public T? Read<T>(string key)
    {
        lock (gate)
        {
            using var c = db.CreateCommand();
            c.CommandText = "SELECT v FROM state WHERE k=$key";
            c.Parameters.AddWithValue("$key", key);
            return c.ExecuteScalar() is string s ? JsonSerializer.Deserialize<T>(s) : default;
        }
    }

    public void Save(params (string Key, object Value)[] entries)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            foreach (var entry in entries)
            {
                using var c = db.CreateCommand();
                c.Transaction = tx;
                c.CommandText = "INSERT OR REPLACE INTO state(k,v) VALUES($key,$value)";
                c.Parameters.AddWithValue("$key", entry.Key);
                c.Parameters.AddWithValue("$value", JsonSerializer.Serialize(entry.Value));
                c.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }
    public void Dispose() => db.Dispose();
}

public record Activation(DateTimeOffset Deadline, string Accepted = "", bool Paused = false)
{
    public string Mode(DateTimeOffset now, string revision) =>
        Paused ? "Paused" : now < Deadline ? "Discovery only" : string.IsNullOrEmpty(Accepted) || Accepted != revision ?
        "Monitoring only" : "Active";
}

public record Issue(int Id, string Resource, string Detail)
{
    public string Key => $"{Id}/{Resource}";
}
public record Applied(Receipt Last, int Repairs, DateTimeOffset? LastRepair = null)
{
    // A policy that refreshes hourly can undo the same revision between many successful task runs.
    public static Applied Observe(Applied? prior, Receipt value)
    {
        if (prior == null || prior.Last.Revision != value.Revision)
            return new(value, 0); // Initial application is expected.
        var recent = prior.LastRepair is DateTimeOffset at && at <= value.At &&
            value.At - at < TimeSpan.FromHours(6);
        if (value.Result == "repaired")
            return new(value, recent ? prior.Repairs + 1 : 1, value.At);
        return recent ? prior with { Last = value } : new(value, 0);
    }
}
public record Signal(int Id, string Resource, string Detail);
public static class Health
{
    // Every cycle supplies a full set. Callers must keep open incidents when a probe is unavailable.
    public static IEnumerable<Signal> Changes(Issue[] old, Issue[] current)
    {
        var previous = old.Select(i => i.Key).ToHashSet();
        var pending = current.Select(i => i.Key).ToHashSet();
        foreach (var i in current.DistinctBy(i => i.Key))
            if (!previous.Contains(i.Key)) yield return new(i.Id, i.Resource, i.Detail);
        foreach (var i in old.DistinctBy(i => i.Key))
            if (!pending.Contains(i.Key)) yield return new(5100, i.Resource, $"Cleared event {i.Id}");
    }

    public static Issue[] Reconcile(Issue[] prior, IEnumerable<Issue> observed, HashSet<string> verified,
        bool inventorySucceeded, bool publicationEvaluated)
    {
        var pending = observed.ToList();
        foreach (var old in prior)
        {
            if (old.Id is >= 4201 and <= 4208)
            {
                // A paused controller, absent host or failed inventory cannot prove a repair.
                if (!verified.Contains(old.Resource) && !pending.Any(i => i.Resource == old.Resource && i.Id is >= 4201 and <= 4208))
                    pending.Add(old);
            }
            else if (!inventorySucceeded && (old.Id == 3100 || old.Id is >= 4210 and < 4400) ||
                !publicationEvaluated && old.Id is 4403 or 4404)
                pending.Add(old);
        }
        return pending.DistinctBy(x => x.Key).ToArray();
    }

    public static Issue? Check(string host, DateTimeOffset eligible, Publication list, Receipt? receipt,
        DateTimeOffset now, TimeSpan grace, int repeatedRepairs = 0)
    {
        var start = eligible > list.Published ? eligible : list.Published;
        var pastGrace = now - start >= grace;
        if (receipt == null || receipt.At < eligible)
            return pastGrace ? new(4201, host, "No verified policy check. Inspect scheduled task, TLS, machine account and endpoint.") : null;
        if (receipt.At > now.AddMinutes(2) || now - receipt.At >= grace)
            return new(4202, host, "Registry readback report is stale. Inspect host task and connectivity.");
        if (receipt.Result == "disabled") return new(4206, host, "FSLogix Profiles is disabled. Check the machine baseline.");
        if (receipt.Result == "cloudcache") return new(4207, host, "Cloud Cache value present. VHDLocations left untouched.");
        if (receipt.Result == "service") return new(4208, host, "FSLogix service is missing or stopped.");
        if (receipt.Result is not ("verified" or "repaired"))
            return new(4203, host, "Helper failed to validate or read back VHDLocations.");
        if (receipt.Revision != list.Revision || receipt.Digest != Publication.Digest(list.Paths))
            return pastGrace ? new(4204, host, "Observed order differs from current publication. Check competing policies and helper version.") : null;
        if (repeatedRepairs >= 2) return new(4205, host, "Repeated repairs of this revision. Check conflicting GPO or Intune policies.");
        return null;
    }
}

// Aggregate evidence only. This detects unexpected distribution, not individual sign-ins.
public record Distribution(long Revision, DateTimeOffset At, int[] Counts, int Consecutive = 0)
{
    public Distribution Next(Publication list, int[] counts, DateTimeOffset now, TimeSpan grace)
    {
        var reset = new Distribution(list.Revision, now, counts);
        if (list.Revision != Revision || Counts.Length != counts.Length || counts.Length < 2 ||
            counts.Length != list.Paths.Length || At < list.Published + grace ||
            now - At > TimeSpan.FromHours(1) || now <= At) return reset;
        if (now - At < TimeSpan.FromMinutes(4)) return this;
        int[] deltas = counts.Zip(Counts, (x, y) => x - y).ToArray();
        if (deltas.Any(d => d < 0) || deltas[0] > 0) return reset;
        if (deltas.Skip(1).Sum() == 0) return this;
        return reset with { Consecutive = Consecutive + 1 };
    }
}

public static class Coverage
{
    // Keep account identifiers confined to the inventory scan.
    public static Issue[] Inspect(string scope, IEnumerable<string[]> observed, int unclassified, int? activeUsers)
    {
        var results = new List<Issue>();
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var repeated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sid in observed.SelectMany(group => group))
            if (!unique.Add(sid)) repeated.Add(sid);
        if (unclassified > 0)
            results.Add(new(4314, scope, $"{unclassified} folders with virtual disks outside the expected naming scheme. Verify inventory before ranking."));
        if (repeated.Count > 0)
            results.Add(new(4315, scope, $"{repeated.Count} identities appear on multiple roots. Preserve all copies and investigate before changing order."));
        if (activeUsers > 0 && unique.Count == 0)
            results.Add(new(4316, scope, "AVD sessions present but no recognized profiles. Verify scope, storage access and naming."));
        return results.ToArray();
    }

    public static bool Incomplete(IEnumerable<Issue> problems) =>
        problems.Any(i => i.Id is 4303 or 4304 or 4314 or 4315 or 4316);
}
