using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
namespace Balancer;

internal sealed partial class Azure
{
    static bool Eq(string x, string y) => string.Equals(x, y, StringComparison.OrdinalIgnoreCase);
    internal static Capacity Describe(string id, JsonNode raw, List<JsonNode> children, Options o, PriceBook? prices)
    {
        var p = raw["properties"]!;
        var uuid = Text(p, "poolId");
        var map = o.Mappings();
        var disks = children.Select(v =>
        {
            var props = v["properties"]!;
            string key = Text(v, "id");
            bool eligible = map.ContainsKey(key) && !o.ExcludedVolumeIds.Contains(key, StringComparer.OrdinalIgnoreCase)
                && Text(props, "isLargeVolume") != "true" && Text(props, "isLargeVolume") != "True";
            return new Disk(key, Text(props, "fileSystemId"), Num(props, "usageThreshold") / (1L << 30),
                Num(props, "throughputMibps"), eligible, Text(props, "networkFeatures") != "Standard");
        }).OrderBy(v => v.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        var total = Num(p, "totalThroughputMibps");
        var size = Num(p, "size") / (1L << 40);
        bool recognized = Enum.TryParse<Tier>(Text(p, "serviceLevel"), true, out var tier);
        bool valid = Eq(Text(raw, "id"), id) && Text(p, "provisioningState") == "Succeeded" && Guid.TryParse(uuid, out _) &&
            Eq(Text(p, "qosType"), "Manual") && size >= 1 && size == Math.Truncate(size) && recognized &&
            children.All(v => Text(v["properties"], "provisioningState") == "Succeeded") &&
            disks.All(d => Guid.TryParse(d.Uuid, out _) && d.Id.StartsWith(id + "/volumes/", StringComparison.OrdinalIgnoreCase) && d.GiB > 0 && d.MiBs > 0) &&
            disks.Sum(d => d.GiB) <= size * 1024 && Scaling.BudgetVerified(total, Num(p, "utilizedThroughputMibps"), disks.Sum(d => d.MiBs));
        var cool = Eq(Text(p, "coolAccess"), "true") || children.Any(v => Eq(Text(v["properties"], "coolAccess"), "true"));
        var compatible = valid && !cool && !Text(p, "encryptionType").Contains("Double", StringComparison.OrdinalIgnoreCase)
            && !Eq(Text(p, "isLargeVolume"), "true") && children.All(v => !Eq(Text(v["properties"], "isLargeVolume"), "true") &&
            string.IsNullOrEmpty(Text(v["properties"], "volumeGroupName")) && v["properties"]?["dataProtection"]?["replication"] == null);
        return new(id, uuid, Text(raw, "location"), new(tier, (int)size, (int)Math.Ceiling(total)), total, disks, valid, compatible, prices);
    }
    async Task<string> Token(CancellationToken ct) => Text(await Get("http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource=https%3A%2F%2Fmanagement.azure.com%2F", null, ct), "access_token");
    async Task<JsonNode?> ReadResource(string id, string token, CancellationToken ct)
    {
        try { return await Get(Arm + id + "?api-version=" + Anf, token, ct); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }
    async Task Write(string id, HttpMethod method, object? body, string token, CancellationToken ct, string? etag = null)
    {
        if (!id.StartsWith("/subscriptions/", StringComparison.OrdinalIgnoreCase) || id.Contains("..") ||
            id.IndexOfAny(['?', '#', '%']) >= 0) throw new InvalidDataException();
        using var req = new HttpRequestMessage(method, Arm + id + "?api-version=" + Anf);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (method == HttpMethod.Put) req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        if (!string.IsNullOrEmpty(etag)) req.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        if (body != null) req.Content = JsonContent.Create(body);
        // Never resend an ambiguous mutation. Reconcile its requested end state on subsequent scans.
        using var response = await http.SendAsync(req, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task Apply(Options o, Capacity[] world, ActionPlan op, Action persist, CancellationToken ct)
    {
        var token = await Token(ct);
        foreach (var pool in world.OrderBy(p => p.Id == op.Pool ? 1 : 0))
        {
            var raw = await ReadResource(pool.Id, token, ct) ?? throw new InvalidOperationException();
            var checkedPool = Describe(pool.Id, raw, await List(pool.Id + "/volumes", Anf, token, ct), o, null);
            if (!checkedPool.Valid || checkedPool.Stamp != pool.Stamp) throw new InvalidOperationException("Pool changed");
        }
        var src = world.Single(p => p.Id == op.Pool && p.Stamp == op.Prior);
        if (op.Kind == Change.Pool && (op.Id != src.Id || op.Target?.Tier != src.Target.Tier || op.Target == src.Target))
            throw new InvalidOperationException("A resize must change the existing pool allocation only.");
        if (op.Kind == Change.Create && (op.Target == null || !Operations.CanTransfer(o, src.Target.Tier, op.Target.Tier)))
            throw new InvalidOperationException("Ineligible target tier.");
        var previous = await ReadResource(op.Id, token, ct);
        if (op.Kind == Change.Create)
        {
            if (previous != null || src.Uuid != op.Uuid || !Operations.Budget(o, world, op.Target!)) throw new InvalidOperationException();
        }
        else
        {
            var p = previous?["properties"];
            if (p == null || Text(p, "provisioningState") != "Succeeded" ||
                Text(p, op.Kind is Change.Pool or Change.Retire ? "poolId" : "fileSystemId") != op.Uuid) throw new InvalidOperationException();
            if (op.Kind is Change.Quota or Change.Rate or Change.Transfer)
            {
                var disk = src.Disks.Single(d => d.Uuid == op.Uuid && d.Eligible);
                if (Num(p, "usageThreshold") != disk.GiB * (1L << 30) || Num(p, "throughputMibps") != disk.MiBs)
                    throw new InvalidOperationException("Volume changed");
            }
            if (op.Kind == Change.Retire)
            {
                if (src.Disks.Length != 0 || (await List(op.Id + "/volumes", Anf, token, ct)).Count != 0 ||
                    (op.Owner == null ? !o.RetirementApprovals.Contains(op.Uuid) :
                    Text(previous?["tags"], "anfBalancerOwner") != op.Owner || previous?["tags"]?.AsObject().Count != 1)) throw new InvalidOperationException();
            }
            if (op.Kind == Change.Transfer)
            {
                if (!world.Any(p => p.Id == op.Destination && p.Uuid == op.DestinationUuid && p.Stamp == op.DestinationStamp &&
                    p.Transferable && src.Transferable && src.Account == p.Account && src.Region == p.Region && Operations.CanTransfer(o, src.Target.Tier, p.Target.Tier)) ||
                    await ReadResource(op.Destination + "/volumes/" + op.Id.Split('/').Last(), token, ct) != null) throw new InvalidOperationException();
                var diag = await List(op.Id + "/providers/Microsoft.Insights/diagnosticSettings", "2021-05-01-preview", token, ct);
                if (diag.Count > 0) throw new InvalidOperationException("Diagnostic settings must first be reconciled.");
            }
        }
        ct.ThrowIfCancellationRequested();
        persist();
        var etag = Text(previous, "etag");
        switch (op.Kind)
        {
            case Change.Pool:
                var props = new Dictionary<string, object>();
                if (op.Target!.TiB != src.Target.TiB) props["size"] = op.Target.TiB * (1L << 40);
                if (op.Target.Tier == Tier.Flexible && op.Target.MiBs != src.Target.MiBs) props["customThroughputMibps"] = op.Target.MiBs;
                await Write(op.Id, HttpMethod.Patch, new { properties = props }, token, ct, etag); break;
            case Change.Quota: await Write(op.Id, HttpMethod.Patch, new { properties = new { usageThreshold = checked((long)op.Value * (1L << 30)) } }, token, ct, etag); break;
            case Change.Rate: await Write(op.Id, HttpMethod.Patch, new { properties = new { throughputMibps = op.Value } }, token, ct, etag); break;
            case Change.Transfer: await Write(op.Id + "/poolChange", HttpMethod.Post, new { newPoolResourceId = op.Destination }, token, ct); break;
            case Change.Create:
                await Write(op.Id, HttpMethod.Put, new
                {
                    location = src.Region,
                    tags = new { anfBalancerOwner = op.Owner },
                    properties = new { size = op.Target!.TiB * (1L << 40), serviceLevel = op.Target.Tier.ToString(), qosType = "Manual" }
                }, token, ct); break;
            case Change.Retire: await Write(op.Id, HttpMethod.Delete, null, token, ct, etag); break;
        }
    }

    public async Task<string?> Confirm(ActionPlan op, Options o, CancellationToken ct)
    {
        var token = await Token(ct);
        var id = op.Kind == Change.Transfer ? op.Destination + "/volumes/" + op.Id.Split('/').Last() : op.Id;
        var current = await ReadResource(id, token, ct);
        if (op.Kind == Change.Retire) return current == null && !(await List(id[..id.LastIndexOf('/')], Anf, token, ct)).Any(p => Eq(Text(p, "id"), id)) ? op.Uuid : null;
        if (current == null || Text(current["properties"], "provisioningState") != "Succeeded") return null;
        var p = current["properties"]!;
        if (op.Kind is Change.Create or Change.Pool)
        {
            var pool = Describe(id, current, await List(id + "/volumes", Anf, token, ct), o, null);
            return pool.Valid && pool.Target == op.Target && (op.Kind == Change.Create ?
                Text(current["tags"], "anfBalancerOwner") == op.Owner && pool.Disks.Length == 0 : op.Uuid == pool.Uuid) ? pool.Uuid : null;
        }
        if (Text(p, "fileSystemId") != op.Uuid) return null;
        bool ok = op.Kind switch
        {
            Change.Quota => Num(p, "usageThreshold") == op.Value * (1L << 30),
            Change.Rate => Num(p, "throughputMibps") == op.Value,
            Change.Transfer => await ReadResource(op.Id, token, ct) == null,
            _ => false
        };
        return ok ? op.Uuid : null;
    }
    public async Task<bool> Drained(Options o, CancellationToken ct)
    {
        var token = await Token(ct);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pool in o.HostPools)
        {
            var hosts = await List(pool + "/sessionHosts", Avd, token, ct);
            if (hosts.Count == 0 || (await List(pool + "/userSessions", Avd, token, ct)).Count != 0) return false;
            foreach (var h in hosts)
            {
                if (h["properties"]?["allowNewSession"]?.GetValue<bool>() != false ||
                    !names.Add(Text(h, "name").Split('/').Last().Split('.')[0])) return false;
            }
        }
        return names.Count > 0 && names.SetEquals(o.Computers.Select(Options.Short));
    }
    public async Task<string?> SnapshotRoot(string id, string root, CancellationToken ct)
    {
        var token = await Token(ct);
        var snaps = await List(id + "/snapshots", Anf, token, ct);
        foreach (var snap in snaps.OrderByDescending(x => Text(x["properties"], "created")))
        {
            var name = Text(snap, "id").Split('/').Last();
            if (Text(snap["properties"], "provisioningState") != "Succeeded" ||
                !System.Text.RegularExpressions.Regex.IsMatch(name, @"^[a-zA-Z0-9][a-zA-Z0-9._-]*$") ||
                !DateTimeOffset.TryParse(Text(snap["properties"], "created"), out var created) ||
                DateTimeOffset.UtcNow - created > TimeSpan.FromDays(1)) continue;
            var path = SnapshotPath(root, name);
            if (Directory.Exists(path)) return path;
        }
        return null;
    }
    internal static string SnapshotPath(string root, string name)
    {
        var parts = root.Split('\\');
        return Path.Combine(new[] { @"\\" + parts[2], parts[3], "~snapshot", name }.Concat(parts.Skip(4)).ToArray());
    }
    public async Task<RecoveryPoint?> Snapshot(string volume, string batch, int days, int reserve, Action<string> intent, CancellationToken ct)
    {
        var token = await Token(ct);
        var id = volume + "/snapshots/balance-" + batch;
        var raw = await ReadResource(volume, token, ct) ?? throw new InvalidDataException();
        if ((await List(volume + "/snapshots", Anf, token, ct)).Count >= 255 - reserve || await ReadResource(id, token, ct) != null) return null;
        intent(id);
        await Write(id, HttpMethod.Put, new { location = Text(raw, "location"), properties = new { } }, token, ct);
        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(3000, ct);
            var p = (await ReadResource(id, token, ct))?["properties"];
            if (Text(p, "provisioningState") == "Succeeded" && Guid.TryParse(Text(p, "snapshotId"), out _))
                return new(volume, Text(p, "snapshotId"), batch, DateTimeOffset.UtcNow.AddDays(days));
        }
        return null;
    }
    public async Task<bool> Expire(RecoveryPoint snap, CancellationToken ct)
    {
        var token = await Token(ct);
        var id = snap.PoolVolumeId + "/snapshots/balance-" + snap.Batch;
        var raw = await ReadResource(id, token, ct);
        if (raw == null) return !(await List(snap.PoolVolumeId + "/snapshots", Anf, token, ct)).Any(s => Text(s, "id") == id);
        if (!snap.CanExpire(snap.PoolVolumeId, Text(raw["properties"], "snapshotId"), false, DateTimeOffset.UtcNow)) return false;
        await Write(id, HttpMethod.Delete, null, token, ct, Text(raw, "etag"));
        return await ReadResource(id, token, ct) == null;
    }
}
