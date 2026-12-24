using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Globalization;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;

namespace Balancer;

internal record Inventory(string[] Active, string[] Offline, string[] Pools, string[] Volumes, Volume[] Ready,
    Issue[] Issues, string[] Recommendations, int Sessions, DateTimeOffset Checked, Capacity[] World, HashSet<string>? SessionSids);
internal sealed partial class Azure : IDisposable
{
    const string Arm = "https://management.azure.com";
    const string Anf = "2025-12-01", Avd = "2024-04-03";
    readonly RegionalPricing pricing = new();
    readonly HttpClient http;
    public Azure() : this(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { }
    internal Azure(HttpMessageHandler transport) => http = new(transport) { Timeout = TimeSpan.FromSeconds(30) };
    readonly ConcurrentDictionary<string, string> users = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, Dictionary<DateOnly, Sample>> history = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, DateOnly> backfilled = new(StringComparer.OrdinalIgnoreCase);
    public void Dispose() { http.Dispose(); pricing.Dispose(); }

    static string Text(JsonNode? p, string field) => p?[field]?.ToString() ?? "";
    static double Num(JsonNode? p, string field) => double.TryParse(Text(p, field), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : -1;
    async Task<JsonNode> Get(string url, string? token, CancellationToken ct)
    {
        var u = new Uri(url);
        if (token != null && u.GetLeftPart(UriPartial.Authority) != Arm) throw new InvalidDataException();
        for (int attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, u);
            if (token == null) req.Headers.Add("Metadata", "true");
            else req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(req, ct);
            if (attempt < 2 && ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests))
            {
                await Task.Delay(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 + attempt * 3), ct);
                continue;
            }
            response.EnsureSuccessStatusCode();
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) ?? throw new InvalidDataException();
        }
    }
    async Task<List<JsonNode>> List(string resource, string version, string token, CancellationToken ct)
    {
        var next = Arm + resource + "?api-version=" + version;
        var list = new List<JsonNode>();
        var seen = new HashSet<string>();
        while (next.Length > 0)
        {
            if (!seen.Add(next)) throw new InvalidDataException("Repeated Azure page");
            var page = await Get(next, token, ct);
            foreach (var node in page["value"]!.AsArray()) list.Add(node!);
            next = Text(page, "nextLink");
        }
        return list;
    }

    internal async Task<(double, Sample[])> Metrics(string id, double quotaGiB, int days, int? concurrent, string token, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var cache = history.GetOrAdd(id, _ => new());
        var needBackfill = cache.Count == 0 || (cache.Keys.Min() > today.AddDays(1 - days) && (!backfilled.TryGetValue(id, out var lastBackfill) || lastBackfill < today));
        var start = needBackfill ? now.AddDays(-days) : now.AddHours(-1);
        var end = now;
        double used = -1;
        DateTimeOffset latest = DateTimeOffset.MinValue;
        // Request bounded time ranges. Never count a missing metric as zero load.
        var updates = new Dictionary<DateOnly, Sample>();
        while (end > start)
        {
            var from = end.AddDays(-7) > start ? end.AddDays(-7) : start;
            var span = Uri.EscapeDataString($"{from.UtcDateTime:O}/{end.UtcDateTime:O}");
            var data = await Get(Arm + id + "/providers/Microsoft.Insights/metrics?api-version=2023-10-01&timespan=" + span +
                "&interval=PT5M&aggregation=Average&metricnames=VolumeLogicalSize,VolumeConsumedSizePercentage,ReadThroughput,WriteThroughput", token, ct);
            var samples = new Dictionary<string, Dictionary<DateTimeOffset, double>>();
            foreach (var m in data["value"]?.AsArray() ?? [])
            {
                var dict = samples[Text(m?["name"], "value")] = new();
                var ts = m?["timeseries"]?.AsArray();
                if (ts == null || ts.Count == 0) continue;
                var pts = ts[0]?["data"]?.AsArray();
                if (pts == null) continue;
                foreach (var pt in pts)
                {
                    var a = Num(pt, "average");
                    if (a >= 0) dict[DateTimeOffset.Parse(Text(pt, "timeStamp"), CultureInfo.InvariantCulture)] = a;
                }
            }
            if (samples.TryGetValue("ReadThroughput", out var reads) &&
                samples.TryGetValue("WriteThroughput", out var writes) &&
                samples.TryGetValue("VolumeLogicalSize", out var sizes) &&
                samples.TryGetValue("VolumeConsumedSizePercentage", out var pcts))
            {
                foreach (var (time, read) in reads)
                {
                    if (!writes.TryGetValue(time, out var write) || !sizes.TryGetValue(time, out var bytes)) continue;
                    if (!pcts.TryGetValue(time, out var pct)) continue;
                    if (time > latest) { latest = time; used = Math.Max(bytes / (1L << 30), quotaGiB * pct / 100); }
                    var day = DateOnly.FromDateTime(time.UtcDateTime);
                    var previous = updates.GetValueOrDefault(day) ?? cache.GetValueOrDefault(day);
                    var con = day == today && concurrent.HasValue ? Math.Max(previous?.Concurrent ?? 0, concurrent.Value) : previous?.Concurrent;
                    updates[day] = new(day, Math.Max(previous?.Peak ?? 0, (read + write) / (1L << 20)), con,
                        Math.Max(previous?.DailyUsedGiB ?? 0, bytes / (1L << 30)));
                }
            }
            end = from;
        }
        if (now - latest > TimeSpan.FromMinutes(30) || latest > now.AddMinutes(2)) throw new InvalidDataException("Stale metrics");
        foreach (var (day, sample) in updates) cache[day] = sample;
        if (needBackfill) backfilled[id] = today;
        return (used, cache.Values.Where(s => s.Day > today.AddDays(-days)).OrderBy(s => s.Day).ToArray());
    }

    static (string[], int?, int) Inspect(string path, HashSet<string>? sessions)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int unsupported = 0;
        foreach (var dir in new DirectoryInfo(path).EnumerateDirectories())
        {
            if (dir.Name.Equals(".anf-balancer", StringComparison.OrdinalIgnoreCase) || dir.Name.Equals("~snapshot", StringComparison.OrdinalIgnoreCase)) continue;
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
            var sid = Regex.Match(dir.Name, @"(?:^|_)(S-1-5-21-\d+-\d+-\d+-\d+)(?:_|$)", RegexOptions.IgnoreCase);
            if (!dir.EnumerateFiles("*.vhd*").Any(f => Regex.IsMatch(f.Name, @"\.vhdx?$", RegexOptions.IgnoreCase))) continue;
            if (!sid.Success) { unsupported++; continue; }
            if (!ids.Add(sid.Groups[1].Value)) throw new InvalidDataException("Ambiguous profile");
        }
        return (ids.ToArray(), sessions == null ? null : ids.Count(sessions.Contains), unsupported);
    }

    public async Task<Inventory> Collect(Options o, CancellationToken ct)
    {
        var imds = await Get("http://169.254.169.254/metadata/instance/compute?api-version=2021-02-01", null, ct);
        if (!Guid.TryParse(Text(imds, "vmId"), out _)) throw new InvalidOperationException("Azure VM required");
        var auth = await Get("http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource=https%3A%2F%2Fmanagement.azure.com%2F", null, ct);
        var token = Text(auth, "access_token");
        var live = new List<string>(); var offline = new List<string>(); var accounts = new HashSet<string>();
        var issues = new ConcurrentBag<Issue>();
        int sessions = 0;
        try
        {
            var vm = await Get(Arm + Text(imds, "resourceId") + "?api-version=2024-07-01", token, ct);
            var adapters = vm["properties"]!["networkProfile"]!["networkInterfaces"]!.AsArray();
            if (adapters.Count == 0) throw new InvalidDataException();
            foreach (var adapter in adapters)
            {
                var nic = await Get(Arm + Text(adapter, "id") + "?api-version=2024-05-01", token, ct);
                var accelerated = nic["properties"]?["enableAcceleratedNetworking"]?.GetValue<bool>();
                if (accelerated != true) issues.Add(new(4311, Text(nic, "name"), accelerated == false ?
                    "Accelerated Networking disabled. Check SMB route and VM compatibility." : "Cannot verify Accelerated Networking."));
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested) { issues.Add(new(4312, "VM", "Cannot verify network adapters. Check VM and NIC read rights.")); }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string pool in o.HostPools)
        {
            foreach (var h in await List(pool + "/sessionHosts", Avd, token, ct))
            {
                var shortName = Text(h, "name").Split('/').Last().Split('.')[0].ToUpperInvariant();
                if (!names.Add(shortName)) throw new InvalidDataException("Ambiguous AVD host identity");
                var status = Text(h["properties"], "status");
                if (status is "Shutdown" or "Deallocated") offline.Add(shortName);
                else
                {
                    live.Add(shortName);
                    if (status != "Available") issues.Add(new(4210, shortName, "AVD status is not Available. Check session host health."));
                }
            }
            foreach (var u in await List(pool + "/userSessions", Avd, token, ct))
            {
                sessions++;
                accounts.Add(Text(u["properties"], "userPrincipalName"));
            }
        }
        var sids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool known = o.HostPools.Length > 0;
        foreach (var account in accounts)
        {
            ct.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            try { sids.Add(users.GetOrAdd(account, a => OperatingSystem.IsWindows() ? new NTAccount(a).Translate(typeof(SecurityIdentifier)).Value : throw new PlatformNotSupportedException())); }
            catch (Exception) { known = false; }
        }
        if (!known) issues.Add(new(4301, o.Scope, "Session-to-profile matching incomplete. Concurrency is unknown."));
        var poolIds = new HashSet<string>(o.Pools, StringComparer.OrdinalIgnoreCase);
        foreach (var a in o.Accounts)
            foreach (var p in await List(a + "/capacityPools", Anf, token, ct)) poolIds.Add(Text(p, "id"));
        var discovered = new List<string>();
        var summaries = new List<string>();
        var ready = new ConcurrentBag<Volume>();
        var observed = new ConcurrentBag<string[]>();
        int unclassifiedProfiles = 0;
        var plans = new List<string>();
        var world = new List<Capacity>();
        var map = o.Mappings();
        foreach (var pool in poolIds)
        {
            var raw = await Get(Arm + pool + "?api-version=" + Anf, token, ct);
            var p = raw["properties"]!;
            var tier = Text(p, "serviceLevel");
            var mode = Text(p, "qosType");
            var size = Num(p, "size") / (1L << 40);
            var rate = Num(p, "totalThroughputMibps");
            var volumes = await List(pool + "/volumes", Anf, token, ct);
            var allocations = volumes.Select(v => new Allocation(Num(v["properties"], "usageThreshold") / (1L << 40),
                Num(v["properties"], "throughputMibps"))).ToArray();
            var spare = size - allocations.Sum(a => a.TiB);
            var allocated = allocations.Sum(a => a.MiBs);
            var spareRate = rate - allocated;
            var selected = o.Pools.Contains(pool, StringComparer.OrdinalIgnoreCase);
            summaries.Add($"{pool}  {Text(p, "poolId")}  {tier} {mode}  {size:n0} TiB, {rate:n0} MiB/s | {volumes.Count} volumes");
            foreach (var v in volumes) discovered.Add(Text(v, "id"));
            if (!selected) continue;
            var unclassified = volumes.Count(v => !map.ContainsKey(Text(v, "id")) && !o.ExcludedVolumeIds.Contains(Text(v, "id"), StringComparer.OrdinalIgnoreCase));
            if (unclassified > 0) issues.Add(new(4310, pool.Split('/').Last(), $"{unclassified} volumes need mapping or exclusion. Verify intended scope."));
            bool valid = mode.Equals("Manual", StringComparison.OrdinalIgnoreCase) && size > 0 && Scaling.BudgetVerified(rate, Num(p, "utilizedThroughputMibps"), allocated) && spare >= 0 &&
                spareRate >= 0 && allocations.All(x => x.MiBs > 0 && x.TiB > 0) && Text(p, "provisioningState") == "Succeeded" &&
                volumes.All(v => Text(v["properties"], "provisioningState") == "Succeeded");
            if (valid && Text(p, "coolAccess").Equals("true", StringComparison.OrdinalIgnoreCase) && tier is "Premium" or "Ultra")
                issues.Add(new(4305, pool.Split('/').Last(), "Cool access. Validate actual available throughput before using this estimate."));
            if (!valid) issues.Add(new(4302, pool.Split('/').Last(), "Incomplete pool budget, operation pending or Auto QoS. Scaling on hold."));
            PriceBook? prices = null;
            if (valid && Enum.TryParse<Tier>(tier, true, out var level))
            {
                var basic = volumes.Any(v => Text(v["properties"], "networkFeatures") != "Standard");
                var min = Scaling.Minimum(level, allocations, basic, new(0, 0));
                if (o.PublicRetailPreview && !volumes.Any(v => Eq(Text(v["properties"], "coolAccess"), "true")) && !Text(p, "coolAccess").Equals("true", StringComparison.OrdinalIgnoreCase) &&
                    !Text(p, "encryptionType").Contains("Double", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var region = Text(raw, "location");
                        var quote = await pricing.Get(region, o.Pricing, ct);
                        if (quote.Warning is { } warning) issues.Add(warning);
                        var book = quote.Book ?? throw new InvalidDataException();
                        if (!book.Current(DateTimeOffset.UtcNow)) throw new InvalidDataException();
                        var before = book.Hourly(new(level, (int)size, (int)Math.Ceiling(rate)));
                        var candidates = Operations.PriceTiers(o, level).Select(t => Scaling.Minimum(t, allocations, basic, new(o.ReserveGiB / 1024d, o.ReserveMiBs)))
                            .Select(x => (Target: x, Rate: book.Hourly(x))).Where(x => x.Rate.HasValue).OrderBy(x => x.Rate).ToList();
                        if (before is not > 0 || candidates.Count == 0) throw new InvalidDataException();
                        prices = book;
                        plans.Add($"{pool.Split('/').Last()} | {quote.Label} | {book.Region} USD {book.Checked:u} | expires {book.Expires:u} | current USD/h {before:F3}");
                        foreach (var option in candidates)
                        {
                            var change = (option.Rate!.Value / before.Value - 1) * 100;
                            var impact = option.Target.Tier == level ? "in place" : $"after retirement | combined USD/h if overlapping {before + option.Rate:F3}";
                            plans.Add($"  {option.Target.Tier} {option.Target.TiB} TiB {option.Target.MiBs} MiB/s {change:+0.0;-0.0;0}% {impact}");
                        }
                    }
                    catch (Exception) when (!ct.IsCancellationRequested) { issues.Add(new(4313, pool.Split('/').Last(), "Retail estimate unavailable. No cost ranking.")); }
                }
                plans.Add($"{pool.Split('/').Last()} nominal allocation floor {min.TiB} TiB / {min.MiBs} MiB/s including excluded volumes. Validate cool access and reservations.");
            }
            world.Add(Describe(pool, raw, volumes, o, prices));
            await Parallel.ForEachAsync(volumes, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (v, cancel) =>
            {
                var id = Text(v, "id");
                var props = v["properties"]!;
                if (!map.TryGetValue(id, out var m) || o.ExcludedVolumeIds.Contains(id, StringComparer.OrdinalIgnoreCase)) return;
                var tag = id.Split('/').Last();
                try
                {
                    if (Text(props, "provisioningState") != "Succeeded" ||
                       !props["protocolTypes"]!.AsArray().Any(x => x?.ToString() == "CIFS") ||
                       !m.Path.Split('\\')[3].Equals(Text(props, "creationToken"), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException();
                    var (identities, con, unclassifiedCount) = Inspect(m.Path, known ? sids : null);
                    observed.Add(identities);
                    Interlocked.Add(ref unclassifiedProfiles, unclassifiedCount);
                    int count = identities.Length;
                    var (used, peaks) = await Metrics(id, Num(props, "usageThreshold") / (1L << 30), o.Timing().HistoryDays, con, token, cancel);
                    var item = new Volume(id, m.Path, pool, used, Num(props, "usageThreshold") / (1L << 30), Num(props, "throughputMibps"), count, peaks);
                    var pressure = Planner.Measure(item, m.Target, o.Percentile);
                    if (pressure.Score >= 100) issues.Add(new(3100, tag, "Profile, capacity or performance target reached."));
                    ready.Add(item);
                }
                catch (Exception e) when (!cancel.IsCancellationRequested)
                {
                    issues.Add(new(4303, tag, "Check SMB inventory, mapping and metric freshness. " + e.GetType().Name));
                }
            });
            if (!valid) continue;
            foreach (var v in ready.Where(v => v.Pool == pool).OrderBy(v => v.Id))
            {
                var demand = Planner.Measure(v, map[v.Id].Target, o.Percentile);
                var resize = Scaling.Suggest(v, demand, spare * 1024, spareRate, demand.Days >= o.Timing().HistoryDays);
                if (o.Capacity != Mode.Off && resize.QuotaGiB is double q)
                {
                    spare -= Math.Max(0, q - v.QuotaGiB) / 1024;
                    plans.Add($"{v.Path} quota {v.QuotaGiB:n0} → {q:n0} GiB");
                }
                if (o.Throughput != Mode.Off && resize.MiBs is double r)
                {
                    spareRate -= Math.Max(0, r - v.MiBs);
                    plans.Add($"{v.Path} throughput {v.MiBs:n0} → {r:n0} MiB/s");
                }
                if (resize.Reason.StartsWith("Pool review")) plans.Add($"{v.Path} {resize.Reason}");
            }
        }
        if (ready.Count != map.Keys.Except(o.ExcludedVolumeIds, StringComparer.OrdinalIgnoreCase).Count())
            issues.Add(new(4304, o.Scope, "Not all mapped volumes could be verified. Holding publication."));
        if (!observed.IsEmpty)
            foreach (var issue in Coverage.Inspect(o.Scope, observed, unclassifiedProfiles, sessions))
                issues.Add(issue);
        return new(live.ToArray(), offline.ToArray(), summaries.ToArray(), discovered.ToArray(), ready.OrderBy(v => v.Path).ToArray(),
            issues.ToArray(), plans.ToArray(), sessions, DateTimeOffset.UtcNow, world.ToArray(), known ? sids : null);
    }
}
