using System.Diagnostics;
using System.Security.AccessControl;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.IO.Pipes;
using System.Text.RegularExpressions;

namespace Balancer;

record Bootstrap(string Endpoint, string Thumbprint, bool LocalDiscovery = false);
record Snapshot(Options Settings, string Version, string Mode, DateTimeOffset Deadline, string Status,
                string Inventory, string Order, string Activity, string HostConfig, string Diagnostics, string Offer, string OfferLabel, Publication? PublishedList = null, HostConfig? Pilot = null, string Probes = "", string[]? DiscoveredHosts = null);
record Published(Publication List, string Signed, string[] Computers);
record Settings(Options Options, Activation Activation);
record Audit(DateTimeOffset At, int Id, string Resource, string Description);

sealed partial class Engine : IDisposable
{
    const string Source = "ANF.FSLogixBalancer";
    public const string PipeName = AdminClient.PipeName;
    readonly Journal db;
    readonly Bootstrap boot;
    readonly Storage storage;
    readonly Azure azure = new();
    readonly object gate = new();
    Settings config;
    Published? published;
    Issue[] incidents;
    List<Audit> log;
    Inventory? inventory;
    Ranking ranking;
    string summary = "Waiting for discovery";
    string report = "No discovery yet";
    string proposed = "";
    string hosts = "";
    string publicKey = "";
    string? listenerFault;
    bool deliveryReady;
    readonly SemaphoreSlim scan = new(0, 1);
    readonly string directory;
    public static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    public Engine()
    {
        directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AnfBalancer");
        boot = JsonSerializer.Deserialize<Bootstrap>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "service.json")))!;
        db = new(Path.Combine(directory, "state.db"));
        storage = new(db, azure, (id, resource, message) => { lock (gate) Record(id, resource, message); });
        config = db.Read<Settings>("settings") ?? new(new(), new(DateTimeOffset.UtcNow.AddHours(24)));
        config.Options.Validate();
        if (boot.LocalDiscovery && (!LabScope.Safe(config.Options) || !string.IsNullOrEmpty(config.Activation.Accepted) || storage.Pending != null))
            throw new InvalidDataException("Local discovery requires clean unaccepted state.");
        db.Save(("settings", config));
        incidents = db.Read<Issue[]>("issues") ?? [];
        log = db.Read<List<Audit>>("activity") ?? [];
        published = db.Read<Published>("publication");
        ranking = db.Read<Ranking>("ranking") ?? Ranking.Empty;
    }

    public void Dispose() { azure.Dispose(); db.Dispose(); scan.Dispose(); }
    readonly AsyncLocal<string?> run = new();
    readonly Dictionary<string, string> decisions = new();
    void Explain(int id, string resource, string message)
    {
        var key = id + "/" + resource;
        if (decisions.GetValueOrDefault(key) == message) return;
        Event(id, resource, message);
        decisions[key] = message;
    }
    void Event(int id, string resource, string description)
    {
        var type = id == 5100 || id < 2000 ? EventLogEntryType.Information : id >= 4400 ? EventLogEntryType.Error : EventLogEntryType.Warning;
        EventLog.WriteEntry(Source, Trail.Line(resource, description, config.Options.Scope,
            config.Options.Version()[..12], run.Value ?? "service"), type, id);
    }
    void Record(int id, string local, string msg)
    {
        log.Insert(0, new(DateTimeOffset.UtcNow, id, local, msg));
        if (log.Count > 500) log.RemoveRange(500, log.Count - 500);
        db.Save(("activity", log));
        Event(id, local, msg);
    }
    string ModeNow() => config.Activation.Mode(DateTimeOffset.UtcNow, config.Options.Version());
    Snapshot Respond(Request request, string caller)
    {
        lock (gate)
        {
            var o = config.Options;
            var activation = config.Activation;
            var version = o.Version();
            if (request.Command != "read")
            {
                if (request.Expected != version) throw new InvalidOperationException("Refresh before changing settings");
                if (boot.LocalDiscovery && (request.Command is not ("save" or "scan" or "test") ||
                    request.Settings is { } draft && !LabScope.Safe(draft)))
                    throw new InvalidOperationException("This local installation permits recommendations only. Installation with HTTPS is required for activation.");
                switch (request.Command)
                {
                    case "save":
                        o = request.Settings ?? throw new InvalidDataException();
                        o.Validate();
                        if (o.Version() != version)
                        {
                            if(storage.HasFlights && (o.Sources().Length>0 || config.Options.Sources().Length>0))
                                throw new InvalidOperationException("Reconcile pending copies and retained originals before editing the drain.");
                            if(o.Sources().Except(db.Read<string[]>("smb-sources/"+o.Scope)??[],StringComparer.OrdinalIgnoreCase).Any())
                                throw new InvalidOperationException("Check and register each source before saving.");
                            if(o.Sources().Length>0 && (storage.Pending!=null || storage.Sequence!=null))
                                throw new InvalidOperationException("Finish the pool operation first.");
                            storage.ClearOffer();
                            activation = activation with { Accepted = "" };
                            summary = "Configuration changed. Review and accept this revision.";
                            if (o.Scope != config.Options.Scope || !o.Paths.SequenceEqual(config.Options.Paths)) ranking = Ranking.Empty;
                            else ranking = ranking with { Candidate = [], Count = 0 };
                            inventory = null;
                            proposed = ""; report = "New inventory pending";
                        }
                        break;
                    case "accept":
                        if (inventory == null || DateTimeOffset.UtcNow - inventory.Checked > TimeSpan.FromMinutes(15))
                            throw new InvalidOperationException("Wait for fresh discovery before accepting.");
                        activation = activation with { Accepted = version, Paused = false };
                        break;
                    case "end": activation = activation with { Deadline = DateTimeOffset.UtcNow }; break;
                    case "pause": storage.ClearOffer(); activation = activation with { Paused = true }; break;
                    case "approve":
                        if (!Admission.Active(o, activation, DateTimeOffset.UtcNow) || storage.Offer is not { } offer || request.Offer != offer.Key())
                            throw new InvalidOperationException("Refresh and review the current paid change");
                        db.Save(("approval", offer.Key()), ("approved-at", DateTimeOffset.UtcNow)); break;
                    case "abandon": storage.AbandonUnused(); break;
                    case "scan": break;
                    case "test": break;
                    default: throw new InvalidDataException();
                }
                var changes = request.Command == "save" ? Trail.Changes(config.Options, o).ToArray() : [];
                var next = new Settings(o, activation);
                db.Save(("settings", next), ("ranking", ranking));
                config = next;
                if (request.Command is "save" or "accept" or "pause" or "end") deliveryReady = false;
                if (scan.CurrentCount == 0) scan.Release();
                Record(request.Command == "test" ? 1002 : 1001, caller,
                    $"Accepted {request.Command}. Previous plan {version[..12]}. Mode {ModeNow()}. Changed settings {changes.Length}. Approval reference {(request.Command=="approve" ? request.Offer : "none")}.");
                foreach (var change in changes) Event(1005, caller, change);
            }
            var publishedText = published == null ? "No publication" : $"Published v{published.List.Revision} on {published.List.Published:u}\r\n" + Lines(published.List.Paths);
            var helper = new HostConfig(boot.Endpoint, o.Scope, publicKey, o.Mappings().Values.Select(v => @"\\" + v.Path.Split('\\')[2]).Concat(o.Sources()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
            var freshness = inventory != null && DateTimeOffset.UtcNow - inventory.Checked > TimeSpan.FromMinutes(15) ? "STALE INVENTORY — check service and connectivity.\r\n" : "";
            var early = activation.Deadline > DateTimeOffset.UtcNow ? $"Discovery remaining {activation.Deadline - DateTimeOffset.UtcNow:hh\\:mm}  |  " : "";
            var status = $"{early}{freshness}{summary}\r\nPlan {(activation.Accepted == o.Version() ? "accepted" : "awaiting acceptance")} | Placement {o.Placement}\r\n" +
                $"Storage writes enabled in plan = {o.EnableStorageWrites} | {storage.Status}\r\n" +
                "RemoteApp can launch without the intended profile. Verify persistent storage before sign-out.\r\n" +
                Lines(incidents.Select(x => $"{x.Id}  {x.Resource}  {x.Detail}")) + "\r\n\r\n" + hosts;
            var diagnostics = JsonSerializer.Serialize(new
            {
                GeneratedUtc = DateTimeOffset.UtcNow,
                Version = typeof(Engine).Assembly.GetName().Version?.ToString(),
                Mode = ModeNow(),
                LastInventory = inventory?.Checked,
                DeliveryReady = deliveryReady && freshness.Length == 0,
                Revision = published?.List.Revision,
                RootCount = published?.List.Paths.Length,
                Active = inventory?.Active.Length,
                Offline = inventory?.Offline.Length,
                VerifiedVolumes = inventory?.Ready.Length,
                Issues = incidents.GroupBy(i => i.Id).Select(g => new { EventId = g.Key, Count = g.Count() }),
                Recent = log.Take(50).Select(a => new { a.At, a.Id })
            }, Pretty);
            return new(o, o.Version(), ModeNow(), activation.Deadline, status, report,
                publishedText + "\r\n\r\n" + proposed, Lines(log.Select(x => $"{x.At:u}  {x.Id}  {x.Resource}  {x.Description}")),
                boot.LocalDiscovery ? (boot.Endpoint.Length==0 ? "Local discovery only. Use Monitoring and deployment to prepare pilot HTTPS." : $"Local discovery only. Read-only pilot endpoint {boot.Endpoint}. Live publication disabled.") : publicKey == "" ? "Signing identity unavailable" : JsonSerializer.Serialize(helper, Pretty), diagnostics, storage.Offer?.Key() ?? "", storage.Offer?.Label() ?? "", published?.List,
                boot.Endpoint.Length > 0 && publicKey != "" && listenerFault == null ? helper : null, PilotEvidence(o), inventory?.Active.Concat(inventory.Offline).Distinct().Order().ToArray());
        }
    }
    record Probe(string Deployment, DateTimeOffset When, bool Success);
    string PilotEvidence(Options o)
    {
        if (publicKey.Length==0) return "Pilot HTTPS is not ready.";
        var id=HostConfig.Identity(boot.Endpoint,o.Scope,publicKey,o.Mappings().Values.Select(m=>m.Path).ToArray());
        return Lines(o.Computers.Select(name=>{
            var probe=db.Read<Probe>("pilot/"+o.Scope+"/"+name.ToUpperInvariant());
            return name+"   "+(probe==null ? "No pilot result" :
                $"{probe.When:u}   "+(probe.Deployment!=id ? "Different deployment" : !probe.Success ? "Mismatch" :
                DateTimeOffset.UtcNow-probe.When>TimeSpan.FromMinutes(o.ReportGraceMinutes) ? "Stale" : "Verified pilot"));
        }));
    }
    static string Lines(IEnumerable<string> text) => string.Join("\r\n", text);
    X509Certificate2 Certificate()
    {
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly);
        var cert = store.Certificates.Find(X509FindType.FindByThumbprint, boot.Thumbprint, false).OfType<X509Certificate2>().Single();
        if (DateTime.Now < cert.NotBefore || DateTime.Now >= cert.NotAfter) throw new CryptographicException();
        return cert;
    }
    public async Task Listen(CancellationToken ct)
    {
        if (boot.LocalDiscovery && boot.Endpoint.Length == 0) { await Task.Delay(Timeout.Infinite, ct); return; }
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var listener = new HttpListener { AuthenticationSchemes = AuthenticationSchemes.Negotiate };
                if (!boot.Endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
                listener.Prefixes.Add(boot.Endpoint);
                listener.Start();
                lock (gate) listenerFault = null;
                using var pool = new SemaphoreSlim(16);
                while (!ct.IsCancellationRequested)
                {
                    await pool.WaitAsync(ct);
                    var ctx = await listener.GetContextAsync().WaitAsync(ct);
                    _ = Task.Run(async () =>
                    {
                        try { await Serve(ctx, ct); }
                        catch (Exception) { try { ctx.Response.Abort(); } catch { } }
                        finally { if (!ct.IsCancellationRequested) pool.Release(); }
                    });
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lock (gate) listenerFault = ex.GetType().Name;
                Event(4401, "HTTPS", "Listener unavailable. Check URL reservation and TLS binding.");
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
            }
        }
    }
    async Task Serve(HttpListenerContext ctx, CancellationToken ct)
    {
        using var response = ctx.Response;
        var identity = ctx.User?.Identity;
        if (identity is not WindowsIdentity { IsAuthenticated: true } || ctx.Request.HttpMethod != "GET" ||
           ctx.Request.Url?.AbsolutePath != new Uri(boot.Endpoint).AbsolutePath)
        {
            response.StatusCode = 403; return;
        }
        string account = identity.Name ?? string.Empty;
        byte[] bytes;
        lock (gate)
        {
            if (ctx.Request.Headers["X-ANF-Probe"] is string probe)
            {
                var o = config.Options;
                if (!o.Computers.Contains(account, StringComparer.OrdinalIgnoreCase) || publicKey.Length == 0)
                { response.StatusCode = 403; return; }
                var paths = o.Mappings().Values.Select(m => m.Path).ToArray();
                var expected = HostConfig.Identity(boot.Endpoint, o.Scope, publicKey, paths);
                if(expected==probe) ObserveSources(o,account,ctx.Request.Headers["X-ANF-Locations"],ctx.Request.Headers["X-ANF-Order"]);
                bool same = expected == probe && ctx.Request.Headers["X-ANF-Order"] == Publication.Digest(paths);
                db.Save(("pilot/"+o.Scope+"/"+account.ToUpperInvariant(),new Probe(probe.Length==64?probe:"",DateTimeOffset.UtcNow,same)));
                decisions.Remove((same ? "4214/" : "1110/") + account);
                Explain(same ? 1110 : 4214, account, same
                    ? $"Pilot check passed. Authenticated computer, deployment {expected} and registry order match. No changes."
                    : $"Pilot mismatch. Check the exported package, FSLogix prerequisites and path order. Expected {expected}.");
                response.StatusCode = same ? 204 : 409;
                return;
            }
            var pub = published;
            if (!deliveryReady || pub == null || publicKey == "" || ModeNow() != "Active" || config.Options.Placement != Mode.Automatic ||
                pub.List.Scope != config.Options.Scope || inventory == null ||
                DateTimeOffset.UtcNow - inventory.Checked > TimeSpan.FromMinutes(15))
            {
                response.StatusCode = 503; return;
            }
            if (!pub.Computers.Contains(account, StringComparer.OrdinalIgnoreCase) ||
               !config.Options.Computers.Contains(account, StringComparer.OrdinalIgnoreCase))
            {
                response.StatusCode = 403; return;
            }
            ObserveSources(config.Options,account,ctx.Request.Headers["X-ANF-Locations"],null);
            string key = "check/" + pub.List.Scope + "/" + Options.Short(account);
            var hdr = ctx.Request.Headers["X-ANF-Observed"];
            if (hdr != null)
            {
                var fields = hdr.Split('/');
                if (fields.Length != 3 || !long.TryParse(fields[0], out long n) || n < 0 ||
                    !Regex.IsMatch(fields[1], @"^(?:[A-F0-9]{64}|-)$") ||
                    fields[2] is not ("verified" or "repaired" or "mismatch" or "error" or "disabled" or "cloudcache" or "service"))
                {
                    response.StatusCode = 400; return;
                }
                var receipt = new Receipt(n, fields[1], fields[2], DateTimeOffset.UtcNow);
                var prev = db.Read<Applied>(key);
                db.Save((key, Applied.Observe(prev, receipt)));
                if (prev?.Last.Revision != n || prev.Last.Result != receipt.Result || prev.Last.Digest != receipt.Digest || receipt.Result == "repaired")
                    Event(1101, account, $"Host reported {receipt.Result} for v{n}. Expected v{pub.List.Revision}. Ordered digest match={receipt.Digest == Publication.Digest(pub.List.Paths)}.");
            }
            bytes = Encoding.ASCII.GetBytes(pub.Signed);
        }
        response.Headers["Cache-Control"] = "no-store";
        response.ContentType = "text/plain";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, ct);
    }

    void CheckHosts(Inventory data, Options o, List<Issue> issues, DateTimeOffset now, HashSet<string> verified)
    {
        var expected = data.Active.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var approved = o.Computers.Select(Options.Short).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var key = "since/" + o.Scope;
        var previous = db.Read<Dictionary<string, DateTimeOffset>>(key) ?? [];
        var since = expected.ToDictionary(h => h, h => previous.GetValueOrDefault(h, now));
        db.Save((key, since));
        var status = new List<string>();
        if (expected.Count + data.Offline.Length == 0 && o.HostPools.Length > 0)
            issues.Add(new(4211, o.Scope, "AVD returned no hosts. Check selected scope."));
        foreach (var stale in approved.Except(expected).Except(data.Offline))
            issues.Add(new(4212, stale, "Expected computer missing from AVD inventory."));
        foreach (var h in expected.Order())
        {
            if (!approved.Contains(h))
            {
                issues.Add(new(4213, h, "Host missing from approved policy audience."));
                continue;
            }
            var observation = db.Read<Applied>("check/" + o.Scope + "/" + h);
            var last = observation?.Last;
            if (!deliveryReady || published == null || published.List.Scope != o.Scope || ModeNow() != "Active" || o.Placement != Mode.Automatic)
            {
                status.Add(h + (ModeNow() == "Active" && o.Placement == Mode.Automatic ? "  Delivery suspended" : "  Live delivery off. See pilot results for read-only checks.")); continue;
            }
            var issue = Health.Check(h, since[h], published.List, last, now, TimeSpan.FromMinutes(o.ReportGraceMinutes), observation?.Repairs ?? 0);
            if (issue != null) issues.Add(issue);
            bool ok = last != null && last.At >= since[h] && last.Revision == published.List.Revision &&
                last.Digest == Publication.Digest(published.List.Paths);
            if (issue == null && ok) verified.Add(h);
            status.Add($"{h}  {issue?.Detail ?? (ok ? "Verified" : "Awaiting readback")}   v{last?.Revision}  {last?.At:u}");
        }
        hosts = Lines(status.Concat(data.Offline.Select(h => h + "  Offline")));
    }

    void Plan(Options o, Inventory data, List<Issue> issues, DateTimeOffset now)
    {
        inventory = data;
        var map = o.Mappings();
        var scores = new Dictionary<string, double>();
        var rows = new List<string>();
        var timing = o.Timing();
        foreach (var v in data.Ready)
        {
            var m = Planner.Measure(v, map[v.Id].Target, o.Percentile);
            scores[v.Path] = m.Score;
            rows.Add($"{v.Path} | {m.Constraint} {m.Score:n0}% | {v.Profiles} profiles | {v.UsedGiB:n0}/{v.QuotaGiB:n0} GiB | " +
                $"P{o.Percentile} {m.Typical:n1} max {m.Max:n1} MiB/s | {m.Days} days | concurrent peak {v.History.Max(s => s.Concurrent)?.ToString() ?? "unknown"}");
        }
        summary = $"Last inventory {data.Checked:u} | {data.Pools.Length} pools, {data.Volumes.Length} volumes, {data.Sessions} sessions";
        report = Lines(data.Pools.Concat(data.Volumes).Concat(rows).Append("").Append("Scaling preview").Concat(data.Recommendations));
        var complete = data.Ready.Length > 0 && data.Ready.All(v => v.History.Length >= timing.HistoryDays);
        var previousOrder = ranking.Order;
        var candidate = Planner.Review(ranking, scores, timing, DateOnly.FromDateTime(now.UtcDateTime), complete);
        if (ranking.Order.Length == 0)
        {
            scores = map.Values.Where(m => scores.ContainsKey(m.Path)).ToDictionary(m => m.Path, m => scores[m.Path]);
            candidate = Planner.Review(ranking, scores, timing, DateOnly.FromDateTime(now.UtcDateTime), complete);
        }
        if(o.HoldFinalOrder && ranking.Order.Length>0) candidate=ranking;
        if (!Coverage.Incomplete(issues))
        {
            db.Save(("ranking", candidate));
            ranking = candidate;
        }
        var ordered=o.Ordered(ranking.Order);
        proposed = $"Proposed order | {ranking.Count}/{timing.Reviews} sustained reviews\r\n" + Lines(ordered);
        if(o.HoldFinalOrder) proposed+="\r\nFinal migration order held. Resume ranking in Balancing plan.";
        if (!complete) proposed += "\r\nHistory incomplete. Routine reordering held.";
        foreach (var row in rows) Explain(1102, row.Split(" | ")[0], row);
        Explain(1103, o.Scope, data.Recommendations.Length == 0 ? "No scaling recommendation." : string.Join(" / ", data.Recommendations));
        var reason = Coverage.Incomplete(issues) ? "Held because inventory is incomplete" :
            previousOrder.Length == 0 ? "Initialized from the mapped roots" :
            !previousOrder.SequenceEqual(ranking.Order) ? "Proposed order changed after reviewing measured load" :
            !complete ? "Held pending history" : "Retained order after threshold and hold checks";
        Explain(1104, o.Scope, $"{reason}. History required {timing.HistoryDays} days, gap {timing.Gap}, reviews {ranking.Count}/{timing.Reviews}, hold {timing.HoldDays} days. " +
            $"Placement {o.Placement}, mode {ModeNow()}, local discovery={boot.LocalDiscovery}. Order {string.Join(" > ", ranking.Order)}");
        if (Coverage.Incomplete(issues))
        {
            proposed += "\r\nIncomplete or ambiguous inventory. Delivery and new proposals are suspended.";
            return;
        }
        if(o.Sources().Length>0) proposed+="\r\nDrain sources remain searchable at the end. Only active locations receive profiles.";
        var proposals = ranking.Order.Where(scores.ContainsKey).Reverse().Where(p => scores.ContainsKey(p) && scores[p] >= 100)
            .Select(p => new { Source = p, Target = ranking.Order.FirstOrDefault(x => scores.TryGetValue(x, out var load) && load < 100) });
        foreach (var item in proposals.Where(_=>o.Sources().Length==0))
        {
            var target = item.Target ?? "no eligible destination";
            proposed += "\r\nReview " + item.Source + " → " + target;
            Explain(1105, item.Source, $"Review balance toward {target}. Load score {scores[item.Source]:F1} reached the 100 point threshold.");
        }
        if (boot.LocalDiscovery || ModeNow() != "Active" || o.Placement != Mode.Automatic) return;
        if (Coverage.Incomplete(issues) || scores.Count == 0 || ranking.Order.Any(p => !scores.ContainsKey(p))) return;
        if (published != null && published.List.Paths.Except(ordered, StringComparer.OrdinalIgnoreCase).Any())
        {
            issues.Add(new(4403, o.Scope, "Removing an existing root requires a reviewed retirement. Holding list.")); return;
        }
        using var cert = Certificate();
        using var key = cert.GetRSAPrivateKey() ?? throw new CryptographicException();
        if (published != null && published.List.Scope == o.Scope && published.List.Paths.SequenceEqual(ordered) &&
            published.Computers.SequenceEqual(o.Computers) && VerifyCurrent(o)) return;
        var next = new Publication(o.Scope, (published?.List.Revision ?? 0) + 1, ordered, now);
        next.Validate(o.Scope, o.Ordered(map.Values.Select(x => x.Path)), 0, "");
        var message = next.Sign(key);
        Publication.Verify(message, publicKey, o.Scope, next.Paths, 0, "");
        var publication = new Published(next, message, o.Computers);
        db.Save(("publication", publication));
        published = publication;
        Record(1100, o.Scope, $"Published version {next.Revision} with {next.Paths.Length} paths.");
    }
    bool VerifyCurrent(Options o)
    {
        if (published == null) return false;
        try
        {
            var list = published.List;
            Publication.Verify(published.Signed, publicKey, o.Scope, list.Paths, list.Revision, Publication.Digest(list.Paths));
            return true;
        }
        catch { return false; }
    }

    public async Task Run(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            run.Value = Guid.NewGuid().ToString("N");
            Settings snapshot;
            lock (gate) snapshot = config;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            var issues = new List<Issue>();
            Inventory? data = null;
            var effective = snapshot.Options;
            int verifiedCount = 0;
            try
            {
                if (!boot.LocalDiscovery) await storage.Reconcile(snapshot.Options, timeout.Token);
                effective = storage.Mapping.Resolve(snapshot.Options);
                data = await azure.Collect(effective, timeout.Token);
                issues.AddRange(data.Issues);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                issues.Add(new(4400, "Inventory", "Discovery failed. Check managed identity, scope and API availability. " + e.GetType().Name));
            }
            lock (gate)
            {
                if (!ReferenceEquals(config, snapshot)) { Event(1107,"Discovery","Discarded stale inventory because the configuration changed during this scan."); continue; }
                var now = DateTimeOffset.UtcNow;
                if (boot.Endpoint.Length > 0) try
                {
                    using var cert = Certificate();
                    using var key = cert.GetRSAPrivateKey() ?? throw new CryptographicException();
                    publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
                    if (cert.NotAfter < DateTime.Now.AddDays(30)) issues.Add(new(4306, "Certificate", "Certificate expires within 30 days."));
                }
                catch { publicKey = ""; issues.Add(new(4402, "Certificate", "Signing key unavailable or expired.")); }
                if (listenerFault != null) issues.Add(new(4401, "HTTPS", "Listener unavailable."));
                var verified = new HashSet<string>();
                bool evaluated = false;
                deliveryReady = false;
                if (data != null)
                {
                    try
                    {
                        if (storage.Pending == null) Plan(effective, data, issues, now);
                        else issues.Add(new(4601, "Storage", "Pending change requires verified readback. All new writes and delivery held."));
                        evaluated = storage.Pending == null && ModeNow() == "Active" && snapshot.Options.Placement == Mode.Automatic &&
                            !Coverage.Incomplete(issues) && data.Ready.Length > 0;
                    }
                    catch (Exception ex) { issues.Add(new(4404, "Publisher", "Failed to compute or verify publication. " + ex.GetType().Name)); }
                    deliveryReady = evaluated && published != null && VerifyCurrent(snapshot.Options) &&
                        published.List.Paths.SequenceEqual(effective.Ordered(ranking.Order)) &&
                        published.Computers.SequenceEqual(snapshot.Options.Computers) &&
                        published.List.Paths.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(data.Ready.Select(v => v.Path).Concat(effective.Sources())) &&
                        !issues.Any(i => i.Id is 4402 or 4403 or 4404);
                    if (!deliveryReady && evaluated && !issues.Any(i => i.Id is 4402 or 4403 or 4404))
                        issues.Add(new(4404, "Publisher", "No validated publication for current inventory. Hosts keep their last list."));
                    if (Coverage.Incomplete(issues))
                        issues.AddRange(incidents.Where(i => i.Id is 3100 or 4314 or 4315 or 4316 && issues.Any(x => x.Id is 4303 or 4304)));
                    CheckHosts(data, snapshot.Options, issues, now, verified);
                    verifiedCount = verified.Count;
                    if (deliveryReady && published != null)
                    {
                        var byRoot = data.Ready.ToDictionary(v => v.Path, v => v.Profiles);
                        var counts = published.List.Paths.Select(p => byRoot.GetValueOrDefault(p)).ToArray();
                        var prior = db.Read<Distribution>("distribution") ?? new Distribution(0, now, []);
                        var dist = prior.Next(published.List, counts, now, TimeSpan.FromMinutes(snapshot.Options.ReportGraceMinutes));
                        db.Save(("distribution", dist));
                        if (dist.Consecutive >= 3)
                            issues.Add(new(4209, snapshot.Options.Scope, "Repeated growth below the first root only. Check actual mounts, overrides and path availability."));
                    }
                    else issues.AddRange(incidents.Where(i => i.Id == 4209));
                }
                else
                {
                    inventory = null;
                    summary = "Discovery failed. Previous results are stale.";
                    hosts = "Host coverage unknown.";
                    issues.AddRange(incidents.Where(i => i.Id == 4209));
                }
                issues.AddRange(incidents.Where(i => i.Id == 4600));
                if (storage.Pending != null) issues.Add(new(4601, "Storage", "Pending Azure operation. Verify actual resource and request before intervention."));
                var current = Health.Reconcile(incidents, issues, verified, data != null, evaluated);
                foreach (var s in Health.Changes(incidents, current)) Record(s.Id, s.Resource, s.Detail);
                db.Save(("issues", current), ("heartbeat", now));
                incidents = current;
                int syncIssues = current.Count(i => i.Id is >= 4201 and <= 4213);
                Explain(1106, config.Options.Scope, $"Delivery ready={deliveryReady}. Local discovery={boot.LocalDiscovery}. Mode {ModeNow()}. Verified hosts {verified.Count} of {data?.Active.Length.ToString() ?? "unknown"}. Sync issues {syncIssues}. Check host evidence before balancing.");
                Event(1000, "Service", $"Loop complete. DeliveryReady={deliveryReady} Verified={verified.Count} Active={data?.Active.Length.ToString() ?? "unknown"} SyncIssues={syncIssues} OtherIssues={current.Length - syncIssues}");
            }
            lock (gate) Explain(1202, effective.Scope, boot.LocalDiscovery ? "Storage held by local discovery lock." :
                data == null ? "Storage held because discovery failed." : storage.Pending != null ? "Waiting for Azure operation readback." :
                ModeNow() != "Active" ? $"Storage held in {ModeNow()} mode." : $"Active plan. Write authorization={effective.EnableStorageWrites}.");
            bool Authorized()
            {
                lock (gate) return !boot.LocalDiscovery && ReferenceEquals(config, snapshot) && Admission.Active(config.Options, config.Activation, DateTimeOffset.UtcNow) && !ct.IsCancellationRequested;
            }
            if (data != null && storage.Pending == null && Authorized())
            {
                try
                {
                    bool sync;
                    lock (gate) sync = deliveryReady && (effective.Sources().Length==0 || (data.Offline.Length==0 && data.Active.Length==effective.Computers.Length)) && Admission.PlacementReady(effective, data.Active.Length, verifiedCount, incidents);
                    await storage.Tick(snapshot.Options, effective, data, ranking with { Order=effective.Ordered(ranking.Order) }, sync, Authorized, db.Read<string>("approval") ?? "", ct);
                    await CheckCompletion(snapshot,effective,data,sync,verifiedCount,Authorized,ct);
                    lock (gate)
                    {
                        Explain(1203, effective.Scope, storage.Status);
                        if (incidents.Any(i => i.Id == 4600))
                        {
                            incidents = incidents.Where(i => i.Id != 4600).ToArray();
                            db.Save(("issues", incidents));
                            Record(5100, "Storage", "Cleared event 4600");
                        }
                        if (storage.Pending != null) deliveryReady = false;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    lock (gate)
                    {
                        if (storage.Pending != null) deliveryReady = false;
                        if (!incidents.Any(i => i.Id == 4600))
                        {
                            var issue = new Issue(4600, "Storage", "Execution held. Inspect the operation journal and verify storage state. " + ex.GetType().Name);
                            incidents = incidents.Append(issue).ToArray();
                            db.Save(("issues", incidents));
                            Record(issue.Id, issue.Resource, issue.Detail);
                        }
                    }
                }
            }
            await scan.WaitAsync(TimeSpan.FromMinutes(5), ct);
        }
    }

    public async Task Admin(CancellationToken ct)
    {
        var acl = new PipeSecurity();
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
        {
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(sid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        }
        acl.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        while (!ct.IsCancellationRequested)
        {
            using var pipe = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, acl);
            await pipe.WaitForConnectionAsync(ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                using var reader = new StreamReader(pipe, leaveOpen: true);
                using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                var line = await reader.ReadLineAsync(limit.Token) ?? throw new InvalidDataException();
                try
                {
                    run.Value = Guid.NewGuid().ToString("N");
                    var req = JsonSerializer.Deserialize<Request>(line)!;
                    var caller = pipe.GetImpersonationUserName();
                    if(req.Command is "drain-preview" or "drain-save" or "drain-pause" or "drain-clear" or "drain-vaults")
                    {
                        limit.CancelAfter(TimeSpan.FromSeconds(60));
                        var result=await DrainRequest(req,caller,limit.Token);
                        await writer.WriteLineAsync(JsonSerializer.Serialize(result).AsMemory(),limit.Token);
                        continue;
                    }
                    if (req.Command is "sources" or "source-save" or "source-remove")
                    {
                        limit.CancelAfter(TimeSpan.FromSeconds(30));
                        var result=await SourceRequest(req,caller,limit.Token);
                        await writer.WriteLineAsync(JsonSerializer.Serialize(result).AsMemory(),limit.Token);
                        continue;
                    }
                    if (req.Command == "readiness")
                    {
                        limit.CancelAfter(TimeSpan.FromSeconds(90));
                        var snapshot = Respond(new Request("read"),caller);
                        using var client = new Azure();
                        var rows = await client.CheckAccess(snapshot.Settings,boot,limit.Token);
                        foreach (var row in rows) Event(row.Contains("Review") || row.Contains("Check audit") ? 4215 : 1111, caller,row);
                        await writer.WriteLineAsync(JsonSerializer.Serialize(rows).AsMemory(),limit.Token);
                        continue;
                    }
                    var response = Respond(req, caller);
                    await writer.WriteLineAsync(JsonSerializer.Serialize(response).AsMemory(), limit.Token);
                }
                catch (Exception e) { Event(4101, pipe.GetImpersonationUserName(), "Console request rejected. " + e.GetType().Name); await writer.WriteLineAsync(("!" + e.Message).AsMemory(), limit.Token); }
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
        }
    }
}
