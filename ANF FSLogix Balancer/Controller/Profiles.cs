using System.Text.RegularExpressions;
using static Balancer.WindowsFiles;
namespace Balancer;

record Flight(string Id, string Sid, string Name, string From, string To, string SourceId, string StageId, string Digest,
              string Version, DateTimeOffset Expires, BalanceState State, long Bytes, Original Policy, DateTimeOffset? RetainUntil = null)
{
    public string Source => Path.Combine(From, Name);
    public string Target => Path.Combine(To, Name);
    [System.Text.Json.Serialization.JsonIgnore] public string Stage => Path.Combine(Vault(To), Id);
    [System.Text.Json.Serialization.JsonIgnore] public string OriginalPath => Path.Combine(Vault(From), Id);
}
sealed class Profiles(Journal db, Azure azure, Action<int, string, string> log)
{
    List<Flight> Items => db.Read<List<Flight>>("copies") ?? [];
    List<RecoveryPoint> Recovery => db.Read<List<RecoveryPoint>>("snapshots") ?? [];
    public bool Dependencies => Items.Count > 0 || Recovery.Count > 0 || db.Read<string>("snapshot-intent") is { Length: > 0 };
    public bool HasFlights => Items.Count!=0;
    public bool HasWork => Dependencies;
    void Save(Flight item, bool remove = false)
    {
        var all = Items;
        all.RemoveAll(x => x.Id == item.Id);
        if (!remove) all.Add(item);
        db.Save(("copies", all));
    }
    static void Check(bool value) { if (!value) throw new InvalidOperationException("Profile evidence changed"); }
    static bool Matches(string path, string id) => id.Length > 0 && Exists(path) && Identity(path) == id;
    static void Unique(Flight item, Ranking rank, string expected)
    {
        var matches = rank.Order.SelectMany(root => new DirectoryInfo(root).EnumerateDirectories()
            .Where(d => d.Name.Split('_').Contains(item.Sid, StringComparer.OrdinalIgnoreCase))).ToArray();
        Check(matches.Length == 1 && string.Equals(matches[0].FullName, expected, StringComparison.OrdinalIgnoreCase));
    }
    void Discard(Flight item)
    {
        Check(item.State is BalanceState.Staged or BalanceState.Staging or BalanceState.Invalid);
        Check(Matches(item.Source, item.SourceId) && !Exists(item.OriginalPath) && !Exists(item.Target));
        RemoveOwned(item.Stage, item.StageId);
        Save(item, true);
        log(1302, "Balance", "Stale private stage cleared " + item.Id);
    }
    public async Task<string> Start(Options o, Inventory data, Ranking rank, Func<bool> active, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (!o.PrepareOutsideWindow && !Admission.WindowOpen(o, now, 300)) return "Waiting for window";
        if (data.SessionSids == null || rank.Order.Length < 2 || Items.Any(x => x.State != BalanceState.Verified)) return "No eligible batch";
        var map = o.Mappings();
        var vols = data.Ready.ToDictionary(v => v.Path);
        var scores = data.Ready.ToDictionary(v => v.Path, v => Planner.Measure(v, map[v.Id].Target, o.Percentile).Score);
        if(o.Sources().Length>0)
        {
            foreach(var src in rank.Order.Where(o.IsSource))
            {
                var result=await Prepare(src,true);
                if(result!=null)return result;
            }
            if(rank.Order.Where(o.IsSource).All(p=>!new DirectoryInfo(p).EnumerateFileSystemInfos().Any(f=>!Drain.Infrastructure(f.Name,f.Attributes,vols.ContainsKey(p)))))
            {
                var key="drain-empty/"+o.Version();
                if(!db.Read<bool>(key)) {log(1312,"Drain","Sources empty. Review retained originals and host policy before retirement.");db.Save((key,true));}
                return o.Finish==MigrationFinish.Hold ? "Sources empty. Holding paths for review." :
                    "Waiting for completed cleanup, two protected empty scans and all current host reports.";
            }
            return "Waiting for protection, window, readable snapshot or eligible profiles. Review locks and headroom.";
        }
        var source = rank.Order.Reverse().FirstOrDefault(p => scores[p] >= 100 && data.Ready.All(v => v.History.Length >= o.Timing().HistoryDays));
        return source==null ? "Natural placement sufficient" : await Prepare(source,false)??"No eligible batch";

        async Task<string?> Prepare(string source,bool drain)
        {
            var target = drain ? rank.Order.FirstOrDefault(p=>!o.IsSource(p) && vols.TryGetValue(p,out var v)
                && Drain.Eligible(o,v,map[v.Id].Target,scores[p],0,0)) :
                Planner.Destination(source, rank, scores, p => scores[p] < 100 && scores[source] - scores[p] >= o.Timing().Gap &&
                Array.IndexOf(rank.Order, p) < Array.IndexOf(rank.Order, source));
            if (target == null) return "No higher-priority destination with headroom";
            bool protectedRead = await Protected(o, active, 0, ct);
            string? copyRoot = protectedRead ? source : o.PrepareOutsideWindow && vols.ContainsKey(source) ?
                await azure.SnapshotRoot(vols[source].Id, source, ct) : null;
            if (copyRoot == null) return drain ? null : "Waiting for AVD drain and protection or a readable ANF snapshot";
            var dest = vols[target];
            var available = (dest.QuotaGiB * o.CapacityTargetPercent / 100 - dest.UsedGiB) * (1L << 30);
            int n = 0;
            foreach (var dir in new DirectoryInfo(source).EnumerateDirectories())
            {
                ct.ThrowIfCancellationRequested();
                if (!active() || n >= o.BatchSize || dest.Profiles + n >= map[dest.Id].Target.Profiles) break;
                var sid = Regex.Match(dir.Name, @"(?:^|_)(S-1-5-21-\d+-\d+-\d+-\d+)(?:_|$)", RegexOptions.IgnoreCase);
                if (!sid.Success || data.SessionSids.Contains(sid.Groups[1].Value) || Items.Any(i => i.Sid == sid.Groups[1].Value)) continue;
                if (!dir.EnumerateFiles("*.vhd*").Any()) continue;
                var id = Guid.NewGuid().ToString("N");
                var original = Identity(dir.FullName);
                var copyPath = Path.Combine(copyRoot, dir.Name);
                if (!Exists(copyPath)) continue;
                if (protectedRead && !await Protected(o, active, dir.EnumerateFiles().Sum(x => x.Length), ct)) break;
                Proof opened;
                try { opened=Proof.Open(copyPath,ct); }
                catch(IOException e) when(drain && (e.HResult&65535) is 32 or 33) {log(1311,source,"Busy container deferred");continue;}
                using var proof=opened;
                if (drain && n==0)
                {
                    var fit=rank.Order.FirstOrDefault(p=>!o.IsSource(p) && vols.TryGetValue(p,out var v)
                        && Drain.Eligible(o,v,map[v.Id].Target,scores[p],proof.Bytes,0));
                    if(fit==null)continue;
                    target=fit;
                    dest=vols[fit];
                    available=(dest.QuotaGiB*o.CapacityTargetPercent/100-dest.UsedGiB)*(1L<<30);
                }
                if (proof.Bytes > available) continue;
                var item = new Flight(id, sid.Groups[1].Value, dir.Name, source, target, original, "", proof.Digest, o.Version(),
                    now.AddHours(o.StageHours), BalanceState.Staging, proof.Bytes, o.AfterSwitch);
                Unique(item, rank, item.Source);
                Check(!Exists(item.Stage) && !Exists(item.Target) && !Exists(item.OriginalPath) && active());
                Save(item);
                log(1304,source,$"Preparing balance {id} to {target}. Drain={drain}, destination load {scores[target]:F1}, size {proof.Bytes} bytes. Protected read={protectedRead}.");
                Directory.CreateDirectory(item.Stage);
                item = item with { StageId = Identity(item.Stage) };
                Save(item);
                await Copy(copyPath, item.Stage, o.CopyMiBs, ct);
                // robocopy /DCOPY:DAT copies the source directory CreationTime onto item.Stage.
                // Re-record StageId after Copy so Recover/Move/RemoveOwned validate the copied identity.
                item = item with { StageId = Identity(item.Stage) };
                using var copy = Proof.Open(item.Stage, ct);
                Check(copy.Digest == item.Digest && Matches(item.Source, item.SourceId) && Matches(item.Stage, item.StageId) && active());
                Save(item with { State = BalanceState.Staged });
                log(1300, "Balance", "Verified private copy " + id);
                available -= proof.Bytes;
                n++;
            }
            return n==0 ? null : n + " private copies prepared";
        }
    }
    async Task<bool> Protected(Options o, Func<bool> active, long bytes, CancellationToken ct)
    {
        int seconds = checked((int)Math.Ceiling(bytes / (double)(1L << 20) / o.CopyMiBs * 3) + 120);
        return o.ExternalProtectionConfirmed && active() && Admission.WindowOpen(o, DateTimeOffset.UtcNow, seconds)
            && await azure.Drained(o, ct) && active();
    }
    sealed class ProofGroup : IDisposable
    {
        readonly List<Proof> pins = [];
        public void Pin(Flight member, CancellationToken ct)
        {
            var proof = Proof.Open(member.Source, ct);
            pins.Add(proof);
            Check(proof.Digest == member.Digest && Matches(member.Source, member.SourceId));
        }
        public void Dispose() { foreach (var proof in pins) proof.Dispose(); }
    }
    public async Task<bool> Recover(Options o, Inventory data, Ranking rank, bool sync, Func<bool> active, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var batch = new List<Flight>();
        foreach (var item in Items)
        {
            if (!active()) return true;
            Check(rank.Order.Contains(item.From) && rank.Order.Contains(item.To));
            if (item.State is BalanceState.Protected or BalanceState.Published)
            {
                // Never infer authority from directory order after an ambiguous switch.
                if (item.State == BalanceState.Protected && !Exists(item.Target) && Matches(item.Stage, item.StageId) &&
                    await Protected(o, active, item.Bytes, ct))
                {
                    if (!Exists(item.Source) && Matches(item.OriginalPath, item.SourceId))
                    {
                        using var old = Proof.Open(item.OriginalPath, ct);
                        Check(old.Digest == item.Digest);
                        Directory.Move(item.OriginalPath, item.Source);
                        log(1307,item.From,$"Restored original for interrupted balance {item.Id}. No published target found.");
                    }
                    Discard(item with { State = BalanceState.Invalid });
                    continue;
                }
                throw new InvalidDataException("Ambiguous switch");
            }
            if (item.State is BalanceState.Verified or BalanceState.Cleanup)
            {
                if (item.Policy == Original.Review || item.RetainUntil > now) continue;
                Check(sync && o.BalanceProfiles && item.Version == o.Version());
                Cleanup(item, rank, ct);
                continue;
            }
            if (item.State != BalanceState.Staged || !o.BalanceProfiles || item.Version != o.Version() || item.Expires <= now ||
               data.SessionSids == null || data.SessionSids.Contains(item.Sid) || Array.IndexOf(rank.Order, item.From) <= Array.IndexOf(rank.Order, item.To))
            { Discard(item); continue; }
            if (!sync || !await Protected(o, active, item.Bytes, ct)) continue;
            var from = data.Ready.SingleOrDefault(v => v.Path == item.From);
            var to = data.Ready.Single(v => v.Path == item.To);
            var map = o.Mappings();
            if ((!o.IsSource(item.From) && (from==null || Planner.Measure(from, map[from.Id].Target, o.Percentile).Score < 100)) ||
                o.IsSource(item.To) || Planner.Measure(to, map[to.Id].Target, o.Percentile).Score >= 100 ||
               to.Profiles + batch.Count >= map[to.Id].Target.Profiles)
            { Discard(item); continue; }
            Check(Matches(item.Stage, item.StageId) && Matches(item.Source, item.SourceId));
            using var proof = Proof.Open(item.Source, ct);
            if (proof.Digest != item.Digest) { Discard(item); continue; }
            batch.Add(item);
        }
        if (batch.Count > 0 && o.Schedule == ScheduleMode.PreferScheduled && !o.Window().Contains(now) && batch.All(b => b.Expires > now.AddHours(1)))
            return true;
        if (batch.Count > 0 && await Protected(o, active, batch.Sum(i => i.Bytes), ct))
        {
            var batchId = Guid.NewGuid().ToString("N");
            if (o.BatchSnapshots)
            {
                Check(string.IsNullOrEmpty(db.Read<string>("snapshot-intent")));
                var volume = data.Ready.Single(v => v.Path == batch.First().From).Id;
                Check(batch.All(b => b.From == batch[0].From));
                using var locks = new ProofGroup();
                foreach (var member in batch) locks.Pin(member, ct);
                var snapshot = await azure.Snapshot(volume, batchId, o.SnapshotDays, o.SnapshotReserve,
                    id => { Check(active()); db.Save(("snapshot-intent", id)); }, ct) ?? throw new InvalidOperationException();
                log(1305,volume,$"Protected batch {batchId} with snapshot {snapshot.SnapshotId}. Count {batch.Count}. Expires {snapshot.Expiry:u}.");
                var points = Recovery; points.Add(snapshot);
                db.Save(("snapshots", points), ("snapshot-intent", ""));
            }
            foreach (var item in batch)
            {
                if (!await Protected(o, active, item.Bytes, ct)) break;
                using var proof = Proof.Open(item.Source, ct);
                using var copy = Proof.Open(item.Stage, ct);
                if (proof.Digest != item.Digest) { Discard(item); continue; }
                Check(copy.Digest == item.Digest && Matches(item.Source, item.SourceId) && Matches(item.Stage, item.StageId));
                Unique(item, rank, item.Source);
                Check(!Exists(item.Target) && !Exists(item.OriginalPath) && item.Expires > DateTimeOffset.UtcNow && await Protected(o, active, 0, ct));
                var pending = item with { State = BalanceState.Protected };
                Save(pending);
                log(1306,item.From,$"Protected switch {item.Id} to {item.To}. Source and stage verified. Original policy {item.Policy}.");
                Directory.Move(item.Source, item.OriginalPath);
                try
                {
                    Check(!Exists(item.Source) && Matches(item.OriginalPath, item.SourceId) && active());
                    Directory.Move(item.Stage, item.Target);
                }
                catch
                {
                    if (!Exists(item.Target) && !Exists(item.Source) && Matches(item.OriginalPath, item.SourceId) && Matches(item.Stage, item.StageId))
                    {
                        Directory.Move(item.OriginalPath, item.Source);
                        log(1307,item.From,$"Restored original for interrupted balance {item.Id}. No published target found.");
                    }
                    throw;
                }
                Save(pending with { State = BalanceState.Published });
                Unique(item, rank, item.Target);
                using var final = Proof.Open(item.Target, ct);
                Check(final.Digest == item.Digest && Matches(item.Target, item.StageId) && Matches(item.OriginalPath, item.SourceId) && !Exists(item.Source));
                var verified = item with { State = BalanceState.Verified, RetainUntil = item.Policy == Original.Timed ? DateTimeOffset.UtcNow.AddDays(o.KeepOriginalDays) : null };
                if(o.IsSource(item.From))
                {
                    var items=Items;
                    items.RemoveAll(i=>i.Id==item.Id);
                    items.Add(verified);
                    var key="drain-progress/"+item.Version;
                    var progress=db.Read<DrainProgress>(key)??new DrainProgress(0,0);
                    db.Save(("copies",items),(key,new DrainProgress(progress.Completed+1,progress.Bytes+item.Bytes)));
                }
                else Save(verified);
                log(1301, "Balance", "Published and verified " + item.Id);
                if (item.Policy == Original.RemoveAfterVerification && active())
                {
                    proof.Dispose();
                    Cleanup(verified, rank, ct);
                }
            }
            return true;
        }
        if (batch.Count != 0 || Items.Any(x => x.State != BalanceState.Verified)) return true;
        Check(string.IsNullOrEmpty(db.Read<string>("snapshot-intent")));
        foreach (var point in Recovery.Where(x => x.Expiry <= now))
        {
            if (!active() || Items.Count > 0) break;
            Check(await azure.Expire(point, ct));
            log(1308,point.PoolVolumeId,$"Expired batch snapshot {point.SnapshotId} after retention ended at {point.Expiry:u}.");
            var list = Recovery; list.Remove(point); db.Save(("snapshots", list));
            return true;
        }
        return false;
    }
    void Cleanup(Flight item, Ranking rank, CancellationToken ct)
    {
        Unique(item, rank, item.Target);
        Check(!Exists(item.Source) && Matches(item.Target, item.StageId));
        if (item.State == BalanceState.Verified)
        {
            Check(Matches(item.OriginalPath, item.SourceId));
            using var proof = Proof.Open(item.OriginalPath, ct);
            Check(proof.Digest == item.Digest);
            Save(item with { State = BalanceState.Cleanup });
        }
        RemoveOwned(item.OriginalPath, item.SourceId);
        Save(item, true);
        log(1303, "Balance", "Original cleanup confirmed " + item.Id);
    }
}
