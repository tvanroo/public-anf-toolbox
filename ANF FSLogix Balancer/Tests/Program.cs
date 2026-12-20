using Balancer;
using System.Security.Cryptography;
using System.Text.Json;

if (args is ["--feed-probe", var region])
{
    using var pricing = new RegionalPricing();
    var result = await pricing.Get(region, PricingSource.StorageCosts, CancellationToken.None);
    Console.WriteLine($"{region} | {result.Label} | {result.Warning?.Detail}");
    if (result.Book is {} probeBook)
        Console.WriteLine($"USD/h for 2 TiB Premium = {probeBook.Hourly(new(Tier.Premium,2,128))} | 2 TiB Flexible at 256 MiB/s = {probeBook.Hourly(new(Tier.Flexible,2,256))}");
    Environment.ExitCode = result.Book?.Usable(new Options(), DateTimeOffset.UtcNow) == true ? 0 : 2;
    return;
}
int count = 0;
void Check(bool pass, string name)
{
    if (!pass) throw new Exception("FAILED " + name);
    Console.WriteLine("PASS " + name);
    count++;
}
void Reject(Action action, string name)
{
    try { action(); } catch (Exception) { Check(true, name); return; }
    throw new Exception("Unexpected success: " + name);
}
var now = DateTimeOffset.Parse("2026-09-01T12:00:00Z");
var start = now.AddHours(-2);
var grace = TimeSpan.FromMinutes(45);
string a = @"\\anf.corp\profilesA", b = @"\\anf.corp\profilesB";
var publication = new Publication("desktop", 3, [a, b], start);
var digest = Publication.Digest(publication.Paths);
using var rsa = RSA.Create(2048);
var key = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
var signed = publication.Sign(rsa);
Check(Publication.Verify(signed, key, "desktop", [a, b], 2, "").Revision == 3, "signed publication");
Reject(() => Publication.Verify(signed + "x", key, "desktop", [a, b], 2, ""), "tampering rejected");
Reject(() => Publication.Verify(signed, key, "other", [a, b], 2, ""), "wrong audience");
Reject(() => Publication.Verify(signed, key, "desktop", [a], 2, ""), "untrusted root");
Check(Publication.Verify(signed, key, "desktop", [@"\\anf.corp"], 0, "").Paths.Length == 2, "new shares on preapproved ANF servers");
Reject(() => Publication.Verify(signed, key, "desktop", [@"\\anf"], 0, ""), "deny DNS prefix lookalike");
Reject(() => Publication.Verify(signed, key, "desktop", [a, b], 4, ""), "old revision");
Reject(() => Publication.Verify(signed, key, "desktop", [a, b], 3, "tampered"), "revision reuse");
Reject(() => (publication with { Paths = [] }).Validate("desktop", [a, b], 0, ""), "empty order");
Reject(() => (publication with { Paths = [a, a.ToUpperInvariant()] }).Validate("desktop", [a, b], 0, ""), "duplicate roots");
Reject(() => (publication with { Paths = [a + @"\..\other"] }).Validate("desktop", [a], 0, ""), "UNC traversal");
string[] current = [b, a];
Reject(() => Sync.Apply(publication, () => [a, b, @"\\anf.corp\existing"], _ => { }, now), "refuse to lose customer paths");
Check(!Scaling.BudgetVerified(100, 80, 55) && Scaling.BudgetVerified(100, 80, 80), "independent pool readback");
Check(!Scaling.BudgetVerified(100, -1, 0), "unknown allocation is not zero");
var good = Sync.Apply(publication, () => current, v => current = v, now);
Check(good.Result == "repaired" && good.Digest == digest, "readback after change");
Check(Sync.Apply(publication, () => current, _ => throw new Exception(), now).Result == "verified", "idempotent local refresh");
Check(Sync.Apply(publication, () => [b, a], _ => { }, now).Result == "mismatch", "silent write failure");
Issue? Probe(Receipt? r) => Health.Check("host", start, publication, r, now, grace);
Check(Sync.Prerequisite(true, true, true) == "cloudcache" && Probe(good with { Result = "cloudcache" })?.Id == 4207, "Cloud Cache excluded");
Check(Sync.Prerequisite(false, false, true) == "disabled" && Probe(good with { Result = "disabled" })?.Id == 4206, "disabled profiles");
Check(Sync.Prerequisite(true, false, false) == "service" && Probe(good with { Result = "service" })?.Id == 4208, "stopped FSLogix");
Check(Probe(good) == null, "healthy host");
Check(Probe(null)?.Id == 4201, "missing receipt is not success");
Check(Health.Check("host", now, publication, null, now, grace) == null, "new host grace");
Check(Probe(good with { At = now.AddMinutes(-46) })?.Id == 4202, "stale receipt");
Check(Probe(good with { Result = "error" })?.Id == 4203, "helper rejection");
Check(Probe(good with { Digest = Publication.Digest([b, a]) })?.Id == 4204, "wrong order despite matching revision");
Check(Probe(good with { Revision = 2 })?.Id == 4204, "old revision");
Check(Health.Check("host", start, publication, good, now, grace, 2)?.Id == 4205, "policy tug of war");
Check(Probe(good with { Result = "unknown" })?.Id == 4203, "unknown result is not a successful observation");
var applied = Applied.Observe(null, good);
Check(applied.Repairs == 0, "expected initial policy write");
applied = Applied.Observe(applied, good with { At = now.AddMinutes(15) });
applied = Applied.Observe(applied, good with { Result = "verified", At = now.AddMinutes(30) });
applied = Applied.Observe(applied, good with { At = now.AddMinutes(90) });
Check(applied.Repairs == 2, "detect periodic clobber despite clean intermediate scans");
Check(Applied.Observe(applied, good with { Revision = 4 }).Repairs == 0, "new revision is not a repair");
Check(Applied.Observe(applied, good with { At = now.AddHours(8), Result = "verified" }).Repairs == 0, "stable observations age out repairs");
var fault = Probe(null)!;
Check(Health.Changes([fault], [fault]).Count() == 0, "suppress repeats");
Check(Health.Changes([fault], []).Single().Id == 5100, "recovery");
Check(Health.Reconcile([fault], [], new(), false, false).Length == 1, "outage cannot resolve missing checks");
Check(Health.Reconcile([fault], [], new(), true, false).Length == 1, "pause cannot resolve a missing report");
Check(Health.Reconcile([fault], [], new() { "host" }, true, true).Length == 0, "actual readback clears an incident");
var activation = new Activation(now.AddHours(24));
Check(activation.Mode(now, "p") == "Discovery only", "read only first day");
Check(activation.Mode(now.AddHours(25), "p") == "Monitoring only", "no implicit acceptance");
activation = activation with { Accepted = "p" };
Check(activation.Mode(now.AddHours(25), "p") == "Active", "accepted plan");
Check(activation.Mode(now.AddHours(25), "q") == "Monitoring only", "changed plan invalidates approval");
var today = DateOnly.FromDateTime(now.Date);
var day = Timing.For(Sensitivity.Standard);
var rank = new Ranking([a, b], [], 0, today, null);
var scores = new Dictionary<string, double> { { a, 79 }, { b, 60 } };
for (var i = 1; i <= 3; i++)
{
    rank = Planner.Review(rank, scores, day, today.AddDays(i), true);
    Check(rank.Order[0] == (i == 3 ? b : a), "sustained gap day " + i);
}
Check(Planner.Review(rank, new Dictionary<string, double> { { b, 25 } }, day, today.AddDays(5), true) == rank, "preserve missing path");
Check(Planner.Review(rank, scores, day, today.AddDays(4), false).Count == 0, "insufficient history");
// Model the lab's six roots and profile counts with synthetic complete history.
// A burst on day one must not cause a continuing penalty at P90.
{
    int[] counts = [22,0,0,8,0,0];
    var paths = Enumerable.Range(0,6).Select(index=>"root"+index).ToArray();
    var history = Enumerable.Range(0,day.HistoryDays).Select(i=>new Sample(today.AddDays(-i),i==0?90:0,0)).ToArray();
    var targets = new Targets(20,20);
    var pressures = paths.Select((path,i)=>Planner.Measure(new Volume(path,path,"lab",0,200,96,counts[i],history),targets)).ToArray();
    var labScores = paths.Select((path,i)=>(path,i)).ToDictionary(x=>x.path,x=>pressures[x.i].Score);
    var labRank = new Ranking(paths,[],0,today,null);
    Check(pressures[0].Constraint=="Profile count" && pressures[0].Score>=100 && pressures[0].Max==90 && pressures[0].Typical==0,"lab count pressure and isolated throughput spike");
    for(int review=1;review<=3;review++)
    {
        labRank=Planner.Review(labRank,labScores,day,today.AddDays(review),true);
        Check(labRank.Order[0]==paths[review==3?1:0],"lab stable placement review "+review);
    }
    Check(Planner.Destination(paths[0],labRank,labScores,_=>true)==labRank.Order[0],"lab natural and active destinations agree");
}
var v = new Volume("id", a, "pool", 50, 100, 100, 900, [new(today, 50, 350)]);
Check(Planner.Measure(v, new(1000, 600)).Constraint == "Profile count", "count pressure");
Check(Planner.Measure(v, new(1000, 360)).Constraint == "Concurrent profiles", "per-volume override");
Check(Planner.Percentile([1, 2, 3, 4, 5, 6, 7, 8, 9, 500]) == 9, "recurring peak");
var plan = Scaling.Suggest(v with { UsedGiB = 95 }, Planner.Measure(v, new(1000, 600)), 100, 0, false);
Check(plan.QuotaGiB == 119 && plan.MiBs == null, "capacity growth independent");
Check(Scaling.Minimum(Tier.Premium, [new(2, 256)], false, new(0, 0)).TiB == 4, "preserve excluded throughput");
Check(Scaling.Minimum(Tier.Flexible, [new(2, 256)], false, new(0, 0)).TiB == 2, "flexible independent");
Check(!Scaling.Allows([new(Tier.Standard, 40, 640), new(Tier.Standard, 6, 96), new(Tier.Premium, 5, 320)], new(50, 0, 4)), "overlap budget");
var pe = new PoolEvidence("abc", "abc", true, false, false, 0, true, false, false);
Check(Scaling.CanDelete(pe) && !Scaling.CanDelete(pe with { Adopted = true }) && !Scaling.CanDelete(pe with { ActualUuid = "reused" })
    && !Scaling.CanDelete(pe with { Volumes = null }) && !Scaling.CanDelete(pe with { Volumes = 1 }), "pool identity and ownership");
var e = new Evidence(true, true, true, true, true, true, true, true, true, true);
Check(Balance.Advance(BalanceState.Staged, e with { Unchanged = false }) == BalanceState.Invalid, "invalidate stale stage");
Check(Balance.Advance(BalanceState.Staged, e with { SnapshotVerified = false }) != BalanceState.Protected, "snapshot prerequisite");
Check(!Balance.CanDiscard(BalanceState.Invalid, e with { KnownOwnership = false }), "retain uncertain files");
Check(Balance.Advance(BalanceState.Published, e with { Matches = false }) == BalanceState.NeedsReview, "preserve divergent copies");
Check(Balance.CanRemoveOriginal(BalanceState.Verified, e, Original.RemoveAfterVerification, null, now)
    && !Balance.CanRemoveOriginal(BalanceState.Published, e, Original.RemoveAfterVerification, null, now), "only verified original");
var snap = new RecoveryPoint("volume", Guid.NewGuid().ToString(), "batch", now.AddDays(7));
Check(snap.CanExpire("volume", snap.SnapshotId, false, now.AddDays(7)) && !snap.CanExpire("volume", "other", false, now.AddDays(8))
    && !snap.CanExpire("volume", snap.SnapshotId, false, now), "snapshot expiry and identity");
var book = new PriceBook("eastus", now, new() { { "Flexible Service Level Capacity", 0.002m }, { "Flexible Service Level Throughput MiBps", 0.1m } });
Check(book.Hourly(new(Tier.Flexible, 1, 128)) == 2.048m, "Flexible includes baseline");
Check(book.Hourly(new(Tier.Flexible, 1, 138)) == 3.048m, "Flexible paid increment");
Check(book.Hourly(new(Tier.Premium, 1, 64)) == null, "unsupported price is unknown");
Check(new Window([DayOfWeek.Monday], new(23, 0), new(2, 0), "UTC", []).Contains(now.AddHours(-11)), "overnight recurrence");
Check(!new Window([DayOfWeek.Monday], new(23, 0), new(2, 0), "UTC", [today.AddDays(-1)]).Contains(now.AddHours(-11)), "skip date");
{
    const string smbLegacy=@"\\storage.file.core.windows.net\profiles";
    const string anfRoot=@"\\anf.example\profile";
    string[] locations=[anfRoot,smbLegacy];
    Check(LocationReport.Unpack(LocationReport.Pack(locations)).SequenceEqual(locations),"preserve host search order and unmanaged source");
    Check(LocationReport.Unpack("??").Length==0 && LocationReport.Unpack(null).Length==0,"missing and malformed host lists");
    Check(LocationReport.Pack([smbLegacy+"\n"+anfRoot])=="-" && LocationReport.Pack([smbLegacy+@"\..\oops"])=="-","reject malformed location report");
    Check(LocationReport.Pack(Enumerable.Repeat(smbLegacy,200).ToArray())=="-","oversize list never partially reported");
    var scope=new Options{Computers=[@"LAB\A$",@"LAB\B$",@"LAB\C$",@"LAB\D$"]};
    var reports=SourceInventory.Collect(scope,now,h=>h switch {
        @"LAB\A$"=>new(now,locations),
        @"LAB\B$"=>new(now,[smbLegacy.ToUpperInvariant()+@"\",smbLegacy]),
        @"LAB\C$"=>new(now.AddDays(-1),[smbLegacy]),
        _=>null
    });
    Check(reports.Choices.Length==2 && reports.Choices[1].Hosts.SequenceEqual(scope.Computers.Take(2)),"deduplicate by UNC and approved host");
    Check(reports.Missing.SequenceEqual(scope.Computers.Skip(2)),"stale and absent hosts remain visible");
    Check(SmbSource.Validate(smbLegacy+@"\",[],[])==smbLegacy,"manual UNC fallback");
    Check(SmbSource.Validate(anfRoot,[],[anfRoot])==anfRoot,"select existing managed path");
    Reject(()=>SmbSource.Validate(smbLegacy+@"\child",[smbLegacy],[]),"overlapping SMB source");
    Reject(()=>SmbSource.Validate(@"\\server\C$",[],[]),"avoid administrative drive");
    Reject(()=>SmbSource.Validate(@"\\server\profiles\..\other",[],[]),"reject parent traversal");
}
{
    string[] active=[@"\\lab\fast",@"\\lab\room",@"\\lab\old"];
    Check(Drain.Infrastructure("~snapshot",FileAttributes.Hidden|FileAttributes.Directory,true),"managed ANF snapshot directory is infrastructure");
    Check(!Drain.Infrastructure("~snapshot",FileAttributes.Hidden|FileAttributes.Directory,false),"unmanaged snapshot names still require review");
    Check(!Drain.Infrastructure("~snapshot",FileAttributes.Directory,true),"visible non-system directory requires review");
    var draining=new Options{DrainSources=[active[0],@"\\outside\share"]};
    Drain.Validate(draining,active);
    Check(draining.Ordered(active).SequenceEqual(new[]{active[1],active[2],active[0],@"\\outside\share"}),"drain managed and external sources last");
    Check(draining.Ordered(draining.Ordered(active)).SequenceEqual(draining.Ordered(active)),"drain order stable");
    Check(draining.Ordered(active.Reverse()).First()==active[2],"drain honors active priority changes");
    Reject(()=>Drain.Validate(new Options{DrainSources=active},active),"no drain of final destination");
    Reject(()=>Drain.Validate(new Options{DrainSources=[active[0],active[0].ToUpperInvariant()]},active),"duplicate drain");
    Reject(()=>Drain.Validate(new Options{DrainSources=[@"\\outside\share"],BatchSnapshots=true},active),"external snapshot needs separate protection");
    var drainDisk=new Volume("vol",active[1],"pool",20,100,16,5,[]);
    Check(Drain.Eligible(draining,drainDisk,new(10,10),10,4096,0),"drain accepts eligible destination");
    Check(!Drain.Eligible(draining,drainDisk with{Path=active[0]},new(10,10),0,0,0),"never drain back to source");
    Check(!Drain.Eligible(draining,drainDisk,new(10,10),10,4096,5),"drain enforces profile count");
    Check(!Drain.Eligible(draining,drainDisk,new(10,10),10,81L<<30,0),"drain capacity ceiling");
    Check(!Drain.Eligible(draining,drainDisk,new(10,10),100,0,0),"drain performance ceiling");
    Check(!JsonSerializer.Serialize(new Options()).Contains("DrainSources"),"legacy plan digest stable");
    Check(Trail.Changes(new Options(),draining).Any() && Trail.Changes(draining,new Options()).Any(),"audit add and clear drain");
}
var opts = new Options();
opts.Validate();
Reject(() => new Options { Placement = Mode.Automatic }.Validate(), "no unscoped publication");
var poolId = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/test/providers/Microsoft.NetApp/netAppAccounts/account/capacityPools/pool";
var id = poolId + "/volumes/profiles";
opts.Pools = [poolId];
opts.Paths = [id + @" | \\anf.corp\profiles | | 420"];
opts.TotalProfiles = 850;
opts.Validate();
Check(opts.Mappings()[id].Target == new Targets(850, 420), "independent per-volume overrides");
Check(JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(opts))!.Version() == opts.Version(), "stable approval digest");
var dir = Directory.CreateTempSubdirectory();
try
{
    var path = Path.Combine(dir.FullName, "test.db");
    using (var db = new Journal(path)) db.Save(("state", activation), ("receipt", good));
    using (var db = new Journal(path)) Check(db.Read<Activation>("state") == activation && db.Read<Receipt>("receipt") == good, "durable state across restart");
    var profile = Directory.CreateDirectory(Path.Combine(dir.FullName, "profile"));
    var file = Path.Combine(profile.FullName, "test.vhdx");
    File.WriteAllText(file, "before");
    var originalManifest = Manifest.Inspect(profile.FullName, _ => "acl");
    Check(!originalManifest.SequenceEqual(Manifest.Inspect(profile.FullName, _ => "different")), "security mismatch");
    File.WriteAllText(file, "edited");
    Check(!originalManifest.SequenceEqual(Manifest.Inspect(profile.FullName, _ => "acl")), "same-length corruption");
}
finally { dir.Delete(true); }


var distribution = new Distribution(3, now, [10, 10]);
for (int tick = 1; tick <= 3; tick++)
    distribution = distribution.Next(publication, [10, 10 + tick], now.AddMinutes(5 * tick), grace);
Check(distribution.Consecutive == 3, "lower roots grow despite good receipts");
Check(distribution.Next(publication, [11, 13], now.AddMinutes(20), grace).Consecutive == 0, "primary growth clears suspicion");
Check(distribution.Next(publication with { Revision = 4 }, [10, 14], now.AddMinutes(20), grace).Consecutive == 0, "new publication resets signal");
Check(distribution.Next(publication, [8, 15], now.AddMinutes(20), grace).Consecutive == 0, "do not confuse changed totals with placements");
Check(Coverage.Inspect("test", [["A"], ["B"]], 0, 1).Length == 0, "distinct accounts across roots");
var duplicated = Coverage.Inspect("test", [["PERSON"], ["person"]], 0, 1);
Check(duplicated.Single().Id == 4315 && !duplicated[0].Detail.Contains("PERSON") && Coverage.Incomplete(duplicated), "multiple copies suspend order and redact account");
Check(Coverage.Inspect("test", [[]], 0, 2).Single().Id == 4316, "empty inventory contradicts AVD");
Check(Coverage.Inspect("test", [[]], 0, 0).Length == 0, "valid empty initial storage");
Check(Coverage.Inspect("test", [["A"]], 1, 1).Single().Id == 4314, "unrecognized layout");
Check(!Coverage.Incomplete([new(4201, "host", "late")]), "host alert does not block policy recovery");
var limits = new Options
{
    Pools = [poolId],
    Paths = [id + " | " + a],
    Capacity = Mode.Automatic,
    Throughput = Mode.Automatic,
    MaximumVolumeGiB = 2048,
    MaximumVolumeMiBs = 1000,
    MaxPoolCount = 3,
    MaxTotalTiB = 20,
    MaxFlexibleMiBs = 1000,
    MaximumPoolTiB = 12,
    MaximumPoolMiBs = 2000,
    ReserveGiB = 0,
    ReserveMiBs = 0,
    MinimumVolumeGiB = 50
};
var baseline = new Activation(start, limits.Version());
Check(!Admission.Active(limits, baseline, now), "storage mutation master defaults off");
limits.EnableStorageWrites = true; limits.Validate();
Check(!Admission.Active(limits, baseline, now), "write enable needs new approval");
baseline = baseline with { Accepted = limits.Version() };
Check(Admission.Active(limits, baseline, now) && !Admission.Active(limits, baseline with { Paused = true }, now), "pause revokes storage authorization");
var disk = new Disk(id, "disk", 100, 40, true, false);
var layout = new Capacity(poolId, "pool", "test", new(Tier.Premium, 2, 128), 128, [disk], true, true);
var named = v with { Id = id, Pool = poolId, MiBs = 40, UsedGiB = 96, History = [new(today, 20, 0)] };
var change = Operations.Resize(limits, [layout], [named], _ => true);
Check(change is { Kind: Change.Quota, Value: 120 }, "live quota calculation");
Check(Operations.Resize(limits, [layout with { Valid = false }], [named], _ => true) == null, "stale allocation holds execution");
Check(Operations.Resize(limits, [layout with { Disks = [disk with { Eligible = false }] }], [named], _ => true) == null, "excluded volume stays unchanged");
limits.Capacity = Mode.Off;
var busy = named with { History = [new(today, 60, 0)] };
Check(Operations.Resize(limits, [layout], [busy], _ => true) is { Kind: Change.Rate, Value: 75 }, "independent QoS execution");
var full = layout with { Disks = [disk, new Disk("other", "other-id", 400, 80, false, false)] };
Check(Operations.Resize(limits, [full], [busy], _ => true) == null, "excluded throughput limits growth");
limits.ResizePools = true;
var grow = Operations.Resize(limits, [full], [busy], _ => true)!;
Check(grow is { Kind: Change.Pool, Target.TiB: 3, Target.MiBs: 192 } && !Operations.CanAuto(limits, grow, full), "paid capacity step needs authorization");
limits.AllowPaidGrowth = true;
Check(Operations.CanAuto(limits, grow, full), "opt-in paid pool expansion");
var flexible = full with { Target = new(Tier.Flexible, 2, 128) };
Check(Operations.Resize(limits, [flexible], [busy], _ => true) is { Kind: Change.Pool, Target.TiB: 2, Target.MiBs: 155 }, "Flexible rate independent of quota");
limits.MaxFlexibleMiBs = 140;
Check(Operations.Resize(limits, [flexible], [busy], _ => true) == null, "hard Flexible ceiling");
limits.MaxFlexibleMiBs = 1000;
limits.AllowReductions = true;
limits.Throughput = Mode.Off;
Check(Operations.Resize(limits, [layout], [], _ => false) == null, "shrink requires sustained observations");
Check(Operations.Resize(limits, [layout], [], _ => true) is { Kind: Change.Pool, Target.TiB: 1 }, "release spare capacity");
Check(Operations.Resize(limits, [full], [], _ => true) == null, "preserve capacity for excluded work");
Check(Operations.Forecast(named with { History = [new(today.AddDays(-1), 1, 0, 80), new(today, 1, 0, 96)] }) == 112, "one day projected demand");
limits.OptimizePools = true;
limits.CreatePools = true;
limits.Pricing = PricingSource.AzureRetail;
var priced = layout with { Prices = new PriceBook("test", now, new() { { "Premium Capacity", 0.5m }, { "Standard Capacity", 0.02m } }) };
Check(Operations.Optimize(limits, [priced], null, now) == null, "retirement-dependent plan withheld");
limits.StartBeforeRetirementApproval = true;
var create = Operations.Optimize(limits, [priced], null, now)!;
Check(create is { Kind: Change.Create, Target.Tier: Tier.Standard, Target.TiB: 3 }, "least cost eligible new pool");
Check(Operations.Optimize(limits, [priced with { Prices = priced.Prices! with { Verified = false } }], null, now) == null, "unverified quotes block creation");
Check(Operations.Optimize(limits, [priced with { Prices = priced.Prices! with { Expires = now } }], null, now) == null, "expired feed blocks creation even within 24 hours");
Check(Operations.NeedsPriceCheck(grow, full, false) && !Operations.NeedsPriceCheck(grow, full, true), "paid growth requires rates or manual approval");
limits.MaxTotalTiB = 4;
Check(Operations.Optimize(limits, [priced], null, now) == null, "old and new pools both count");
limits.MaxTotalTiB = 20;
var dst = priced with { Id = create.Id, Uuid = "replacement", Target = create.Target!, AvailableRate = 48, Disks = [] };
var tr = new Transition(poolId, "pool", dst.Id, dst.Uuid, ["disk"], create.Owner!, now);
Check(Operations.Optimize(limits, [priced with { Prices = priced.Prices! with { Verified = false } }, dst], tr, now) == null, "unverified pricing holds resumed transfer");
var transfer = Operations.Optimize(limits, [priced, dst], tr, now)!;
Check(transfer is { Kind: Change.Transfer, Uuid: "disk" }, "resume provisioned pool transition");
Check(Operations.Optimize(limits, [priced, dst with { Uuid = "different" }], tr, now) == null, "reject replaced destination");
Check(Operations.Optimize(limits, [priced, dst], tr with { Failed = true }, now.AddDays(2))?.Kind == Change.Retire, "unused owned pool cleanup");
Check(Operations.Optimize(limits, [priced, dst], tr with { Failed = true, Used = true }, now.AddDays(2)) == null, "used pool cannot be compensated");
var remapped = Bindings.Empty.Complete(create, dst.Uuid).Complete(transfer, disk.Uuid).Resolve(limits);
Check(remapped.Mappings().ContainsKey(dst.Id + "/volumes/profiles") && remapped.Pools.Contains(dst.Id), "new ARM id keeps SMB mapping");
Check(Operations.Optimize(limits, [priced with { Prices = priced.Prices! with { Checked = now.AddDays(-2) } }], null, now) == null, "stale pricing prevents new pool");
limits.Placement = Mode.Automatic;
Check(Admission.PlacementReady(limits, 2, 2, []) && !Admission.PlacementReady(limits, 2, 1, []) && !Admission.PlacementReady(limits, 2, 2, [fault]), "switch gated on observed policy");
limits.Days = [today.DayOfWeek]; limits.LocalStart = "11:00"; limits.LocalEnd = "12:03"; limits.TimeZone = "UTC";
Check(Admission.WindowOpen(limits, now, 120) && !Admission.WindowOpen(limits, now, 240), "work must fit within window");
var legacy = new Options { AllowedTiers = Enum.GetValues<Tier>() };
Check(Operations.PriceTiers(legacy, Tier.Flexible).SequenceEqual([Tier.Flexible]), "Flexible pricing only compares in-place allocation");
Check(!Operations.PriceTiers(legacy, Tier.Standard).Contains(Tier.Flexible), "classic price comparisons exclude Flexible in legacy configurations");
foreach (var fromTier in Enum.GetValues<Tier>())
    foreach (var toTier in Enum.GetValues<Tier>())
        Check(Operations.CanTransfer(legacy, fromTier, toTier) == (fromTier != Tier.Flexible && toTier != Tier.Flexible), $"pool transfer rule {fromTier} to {toTier}");
legacy.AllowPremiumDestination = false;
Check(!Operations.CanTransfer(legacy, Tier.Ultra, Tier.Premium) && Operations.CanTransfer(legacy, Tier.Premium, Tier.Ultra), "destination switches only filter targets");
var flexibleDest = dst with { Target = new(Tier.Flexible, 3, 155), AvailableRate = 155 };
var flexibleSrc = priced with { Target = new(Tier.Flexible, 2, 128) };
Check(Operations.Optimize(limits, [priced, flexibleDest], tr, now) == null && Operations.Optimize(limits, [flexibleSrc, dst], tr, now) == null, "resumed changes cannot cross Flexible boundary");
Check(Operations.Optimize(limits, [flexibleSrc, flexibleDest], null, now) == null, "Flexible never originates a pool move");
await PricingChecks.Run(Check);
await LabChecks.Run(Check);
await FakeArm.Exercise(poolId, id, Check);
var vmId="/subscriptions/12345678-1234-1234-1234-123456789012/resourceGroups/lab/providers/Microsoft.Compute/virtualMachines/bal01";
var planTemplate=File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"controller.json"));
var mp=new MonitorPlan(vmId,"eastus2","","eastus2",true,true,"");
mp=mp with {Workspace=mp.NewWorkspace};
var monitor=mp.Template(planTemplate);
Check(monitor["parameters"]!["createWorkspace"]!["defaultValue"]!.GetValue<bool>() &&
      monitor["parameters"]!["vmName"]!["defaultValue"]!.ToString()=="bal01" &&
      !monitor["parameters"]!["enableAlerts"]!["defaultValue"]!.GetValue<bool>(), "monitor defaults and alert consent");
Check(monitor["resources"]!.AsArray().Any(n=>n!["type"]!.ToString()=="Microsoft.Insights/workbooks"),"workbook embedded");
var mark=Guid.NewGuid();
Check(mp.Query(mark).Contains(mark.ToString()) && mp.Query(mark).Contains(vmId),"VM and marker correlation");
Reject(()=>(mp with {Workspace=mp.Workspace+"other"}).Validate(),"refuse unrelated workspace creation");
Reject(()=>(mp with {ActionGroup="https://example.org"}).Validate(),"reject arbitrary webhook");
var existing=mp with {Create=false,Agent=false,ActionGroup=mp.VmGroup+"/providers/Microsoft.Insights/actionGroups/oncall"};
Check(existing.Template(planTemplate)["parameters"]!["enableAlerts"]!["defaultValue"]!.GetValue<bool>(), "alerts explicitly enabled");
var endpoint="https://bal.example:8443/anf/";
var publicKeyTest=Convert.ToBase64String(RandomNumberGenerator.GetBytes(128));
var identityTest=HostConfig.Identity(endpoint,"pilot",publicKeyTest,[a,b]);
Check(identityTest!=HostConfig.Identity(endpoint,"pilot",publicKeyTest,[b,a]) &&
      identityTest!=HostConfig.Identity(endpoint,"other",publicKeyTest,[a,b]) &&
      identityTest!=HostConfig.Identity(endpoint+"x","pilot",publicKeyTest,[a,b]),"pilot binds endpoint, scope and path order");
Check(Trail.Changes(new Options(),new Options{Scope="demo"}).Single().Contains("demo"),"only changed settings logged");
var lineTest=Trail.Line("vm|x","review\r\n"+new string('a',18000),"pilot","v1","r1");
Check(lineTest.Length<15000 && !lineTest.Contains('\n') && lineTest.EndsWith("Run=r1"),"bounded single-line event preserves correlation");
await PipeTests.Run(Check);
MigrationTests.Run(poolId,now,Check,Reject);
Console.WriteLine($"{count} checks passed");
