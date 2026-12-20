namespace Balancer;

internal sealed class Storage(Journal db, Azure azure, Action<int, string, string> record)
{
    public Bindings Mapping => db.Read<Bindings>("bindings") ?? Bindings.Empty;
    public PendingOperation? Pending => db.Read<PendingOperation>("pending-arm");
    public Transition? Sequence => db.Read<Transition>("transfer");
    public bool Busy => profiles.HasWork || Pending!=null || Sequence!=null;
    public bool HasFlights => profiles.HasFlights;
    public string Status { get; private set; } = "Storage execution disabled";
    readonly Profiles profiles = new(db, azure, record);
    static object Empty => System.Text.Json.JsonDocument.Parse("null").RootElement.Clone();
    public async Task Reconcile(Options original, CancellationToken ct)
    {
        var pending = Pending;
        if (pending == null) return;
        var job = pending.Job;
        Status = "Awaiting Azure readback | " + job.Label();
        var id = await azure.Confirm(job, Mapping.Resolve(original), ct);
        if (id == null) return;
        var mapping = Mapping.Complete(job, id);
        var sequence = pending.Sequence;
        if (job.Kind == Change.Create) sequence = sequence! with { TargetUuid = id };
        if (job.Kind == Change.Transfer)
        {
            var next = sequence!.Disks.Where(x => x != id).ToArray();
            sequence = next.Length == 0 ? null : sequence with { Used = true, Disks = next };
        }
        if (job.Kind == Change.Retire) sequence = null;
        db.Save(("bindings", mapping), ("transfer", (object?)sequence ?? Empty), ("pending-arm", Empty),
            (job.Kind == Change.Retire ? "retired/" + job.Id : "last-change", DateTimeOffset.UtcNow), ("confirmed/" + job.Key(), pending),
            ("cooldown/" + id, DateTimeOffset.UtcNow), ("last-arm", job), ("last-pool-job/" + job.Pool, job));
        Status = "Azure confirmed | " + job.Label();
        record(1201, job.Kind.ToString(), "Azure readback confirmed " + job.Key()[..12] + " " + job.Label());
    }
    bool Sustained(ActionPlan op, int hours)
    {
        var key = "stable/" + op.Id + "/" + op.Kind;
        var old = db.Read<Deferred>(key);
        var now = DateTimeOffset.UtcNow;
        var start = old != null && old.Key == op.Key() && now - old.Seen < TimeSpan.FromMinutes(30) ? old.Since : now;
        db.Save((key, new Deferred(op.Key(), start, now)));
        return now >= start.AddHours(hours);
    }
    public async Task Tick(Options original, Options o, Inventory data, Ranking rank, bool sync, Func<bool> authorized,
        string approval, CancellationToken ct)
    {
        if (Pending != null) throw new InvalidOperationException();
        var now = DateTimeOffset.UtcNow;
        if (!authorized()) { Status = "Storage execution disabled or awaiting activation"; return; }
        if (now - data.Checked > TimeSpan.FromMinutes(10) || Coverage.Incomplete(data.Issues) ||
            data.World.Length != o.Pools.Length || data.World.Any(p => !p.Valid) || data.Issues.Any(i => i.Id is 4302 or 4310))
            throw new InvalidOperationException("Incomplete inventory");
        var world = data.World;
        foreach (var (pool, uuid) in Mapping.Added)
            if (!world.Any(p => p.Id == pool && p.Uuid == uuid)) throw new InvalidOperationException("Pool identity changed");
        if (profiles.HasWork)
        {
            Status = "Reconciling profile batch";
            if (await profiles.Recover(o, data, rank, sync, authorized, ct)) { Status = "Profile batch pending protection, verification or cleanup"; return; }
        }
        if(o.Sources().Length>0)
        {
            ClearOffer();
            Status = !o.BalanceProfiles ? "Drain paused. Enable profile balancing." :
                !sync || data.Offline.Length!=0 || data.Active.Length!=o.Computers.Length ? "Drain waiting for every approved host to report the published order" :
                !o.ExternalProtectionConfirmed ? "Confirm protection across direct RDP and AVD before draining" :
                await profiles.Start(o,data,rank,authorized,ct);
            return;
        }
        var tr = Sequence;
        if (tr is { Used: false, Owner.Length: > 0, Failed: false } && now >= tr.Started.AddHours(o.UnusedPoolHours)
            && world.Any(p => p.Id == tr.Destination && p.Uuid == tr.TargetUuid && p.Disks.Length == 0))
        {
            tr = tr with { Failed = true };
            db.Save(("transfer", tr));
        }
        var job = tr == null ? Operations.Resize(o, world, data.Ready, op => Sustained(op, o.ReductionDelayHours)) : null;
        if (job == null && !profiles.Dependencies)
        {
            if (tr == null && o.OptimizePools)
            {
                var empty = world.FirstOrDefault(p => p.Disks.Length == 0 && p.Transferable && o.RetirementApprovals.Contains(p.Uuid)
                    && db.Read<ActionPlan>("last-pool-job/" + p.Id)?.Kind == Change.Transfer);
                if (empty != null) job = new(Change.Retire, empty.Id, empty.Id, empty.Uuid, empty.Stamp);
            }
            job ??= Operations.Optimize(o, world, tr, now);
        }
        if (job == null)
        {
            ClearOffer();
            if (tr != null) { Status = "Pool transition held. Check target, scope or mark unused creation failed."; return; }
            Status = "No eligible storage change";
            var stressed = data.Ready.Where(v => Planner.Measure(v, o.Mappings()[v.Id].Target, o.Percentile).Score >= 100).Select(v => v.Id).Order().ToArray();
            if (o.BalanceProfiles && sync && data.SessionSids != null && stressed.Length > 0 && Sustained(new ActionPlan(Change.Transfer, "profiles", "profiles", original.Version(), ActionPlan.Hash(new { rank.Order, stressed })), Math.Max(1, o.Timing().Reviews * 24)))
                Status = await profiles.Start(o, data, rank, authorized, ct);
            return;
        }
        var source = world.Single(p => p.Id == job.Pool);
        if (job.Kind == Change.Create && db.Read<DateTimeOffset>("retired/" + job.Id) != default)
        { Status = "Previously retired target. Review the failed optimization before reusing that name."; return; }
        var key = job.Key();
        if (Offer is { } offered && offered.Key() != key) ClearOffer();
        Status = "Next | " + job.Label();
        if (job.Kind == Change.Transfer && now < db.Read<DateTimeOffset>("cooldown/" + job.Uuid).AddHours(24))
        { Status += " | 24-hour transfer hold"; return; }
        if (job.Kind == Change.Pool && source.Target.Tier == Tier.Flexible && job.Target!.MiBs < source.Target.MiBs &&
            now < db.Read<DateTimeOffset>("cooldown/" + source.Uuid).AddHours(24)) { Status += " | Pool throughput reduction held during the 24-hour cooldown"; return; }
        bool approved = approval == key && now - db.Read<DateTimeOffset>("approved-at") <= TimeSpan.FromMinutes(30);
        bool pricingHeld = Operations.NeedsPriceCheck(job, source, approved) && source.Prices?.Usable(o, now) != true;
        if (pricingHeld || (!Operations.CanAuto(o, job, source) && !approved))
        {
            if (job.Kind is Change.Pool or Change.Create)
            {
                db.Save(("offer", job));
                Status += pricingHeld ? " | Pricing unverified. Review paid growth manually." : " | Explicit approval required for paid growth";
            }
            return;
        }
        if (job.Kind is Change.Create or Change.Transfer && tr == null)
            tr = new(source.Id, source.Uuid, job.Destination!, job.DestinationUuid, source.Disks.Where(d => d.Eligible).Select(d => d.Uuid).ToArray(),
                job.Owner ?? "", now);
        await azure.Apply(o, world, job, () =>
        {
            if (!authorized() || DateTimeOffset.UtcNow - data.Checked > TimeSpan.FromMinutes(10)) throw new OperationCanceledException();
            if (Operations.NeedsPriceCheck(job, source, approved) && source.Prices?.Usable(o, DateTimeOffset.UtcNow) != true) throw new InvalidOperationException("Rate card expired");
            db.Save(("pending-arm", new PendingOperation(job, original.Version(), now, tr)), ("offer", Empty), ("approval", ""));
            record(1200, job.Kind.ToString(), "Submitting " + key[..12] + " " + job.Label() + $" Paid approval={approved}");
        }, ct);
        await Reconcile(original, ct);
    }
    public ActionPlan? Offer => db.Read<ActionPlan>("offer");
    public void ClearOffer() => db.Save(("offer", Empty), ("approval", ""));
    public void AbandonUnused()
    {
        if (Pending != null || Sequence is not { Used: false, Owner.Length: > 0 } tr) throw new InvalidOperationException("No confirmed unused creation");
        db.Save(("transfer", tr with { Failed = true }));
    }
}
