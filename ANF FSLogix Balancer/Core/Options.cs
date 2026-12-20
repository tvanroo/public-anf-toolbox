using System.ComponentModel;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
namespace Balancer;

public class Options
{
    [Category("1. Scope"), Description("Azure ANF account resource IDs. One per line.")] public string[] Accounts { get; set; } = [];
    [Category("1. Scope"), Description("Full IDs of selected pools. Empty allows inventory only.")] public string[] Pools { get; set; } = [];
    [Category("1. Scope"), Description("Azure AVD host pool resource IDs.")] public string[] HostPools { get; set; } = [];
    [Category("1. Scope"), Description(@"One line per confirmed volume. Full Azure volume ID | \\server\share | optional total | optional concurrent target.")] public string[] Paths { get; set; } = [];
    [Browsable(false), System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? DrainSources { get; set; }
    [Browsable(false), System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public MigrationFinish Finish { get; set; }
    [Category("1. Scope")] public string[] ExcludedVolumeIds { get; set; } = [];
    [Category("1. Scope"), Description("Approved publication name, e.g. finance.")] public string Scope { get; set; } = "default";
    [Category("1. Scope"), Description(@"Explicit approved computer accounts, e.g. CONTOSO\AVD01$.")] public string[] Computers { get; set; } = [];
    [Category("2. Policy"), Description("Keep the final migration order available without further ranking changes."), System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HoldFinalOrder { get; set; }
    [Category("2. Policy")] public Mode Placement { get; set; } = Mode.Recommend;
    [Category("2. Policy")] public int ReportGraceMinutes { get; set; } = 45;
    [Category("2. Policy")] public int TotalProfiles { get; set; } = 1000;
    [Category("2. Policy")] public int PeakConcurrent { get; set; } = 600;
    [Category("2. Policy")] public Sensitivity Preset { get; set; } = Sensitivity.Standard;
    [Category("2. Policy")] public bool Customize { get; set; }
    [Category("2. Policy")] public int HistoryDays { get; set; } = 28;
    [Category("2. Policy")] public int Percentile { get; set; } = 90;
    [Category("2. Policy")] public int GapPoints { get; set; } = 10;
    [Category("2. Policy")] public int Reviews { get; set; } = 3;
    [Category("2. Policy")] public int HoldDays { get; set; } = 7;
    [Category("3. Scaling")] public Mode Capacity { get; set; } = Mode.Recommend;
    [Category("3. Scaling")] public Mode Throughput { get; set; } = Mode.Recommend;
    [Category("3. Scaling")] public int MaxPoolCount { get; set; }
    [Category("3. Scaling")] public int MaxTotalTiB { get; set; }
    [Category("3. Scaling")] public int MaxFlexibleMiBs { get; set; }
    [Category("3. Scaling"), Description("StorageCosts requests a public regional rate card and checks it against Azure. AzureRetail contacts only Microsoft.")] public PricingSource Pricing { get; set; } = PricingSource.StorageCosts;
    [Category("3. Scaling"), DisplayName("Enable public pricing")] public bool PublicRetailPreview { get; set; } = true;
    [Browsable(false)] public Tier[] AllowedTiers { get; set; } = [Tier.Standard, Tier.Premium, Tier.Ultra];
    void Allow(Tier tier, bool enabled) => AllowedTiers = Enum.GetValues<Tier>()
        .Where(t => Operations.TransferTier(t) && (t == tier ? enabled : AllowedTiers.Contains(t))).ToArray();
    [Category("5. Pool optimization"), System.Text.Json.Serialization.JsonIgnore]
    public bool AllowStandardDestination { get => AllowedTiers.Contains(Tier.Standard); set => Allow(Tier.Standard, value); }
    [Category("5. Pool optimization"), System.Text.Json.Serialization.JsonIgnore]
    public bool AllowPremiumDestination { get => AllowedTiers.Contains(Tier.Premium); set => Allow(Tier.Premium, value); }
    [Category("5. Pool optimization"), System.Text.Json.Serialization.JsonIgnore]
    public bool AllowUltraDestination { get => AllowedTiers.Contains(Tier.Ultra); set => Allow(Tier.Ultra, value); }
    [Category("4. Balance")] public bool PrepareOutsideWindow { get; set; } = true;
    [Category("4. Balance")] public bool BatchSnapshots { get; set; }
    [Category("4. Balance")] public int SnapshotDays { get; set; } = 7;
    [Category("4. Balance")] public Original AfterSwitch { get; set; } = Original.RemoveAfterVerification;
    [Category("4. Balance")] public int KeepOriginalDays { get; set; } = 1;
    [Category("4. Balance")] public DayOfWeek[] Days { get; set; } = [];
    [Category("4. Balance")] public string LocalStart { get; set; } = "01:00";
    [Category("4. Balance")] public string LocalEnd { get; set; } = "03:00";
    [Category("0. Execution"), Description("Default off. Requires a separately accepted revision. Enable only on an isolated pilot.")] public bool EnableStorageWrites { get; set; }
    [Category("0. Execution")] public bool AllowPaidGrowth { get; set; }
    [Category("3. Scaling")] public bool ResizePools { get; set; }
    [Category("3. Scaling")] public bool AllowReductions { get; set; }
    [Category("3. Scaling")] public int MinimumVolumeGiB { get; set; } = 100;
    [Category("3. Scaling")] public int MaximumVolumeGiB { get; set; }
    [Category("3. Scaling")] public int MinimumVolumeMiBs { get; set; } = 4;
    [Category("3. Scaling")] public int MaximumVolumeMiBs { get; set; }
    [Category("3. Scaling")] public int MaximumPoolTiB { get; set; }
    [Category("3. Scaling")] public int MaximumPoolMiBs { get; set; }
    [Category("3. Scaling")] public int ReserveGiB { get; set; } = 100;
    [Category("3. Scaling")] public int ReserveMiBs { get; set; } = 8;
    [Category("3. Scaling")] public int CapacityTargetPercent { get; set; } = 80;
    [Category("3. Scaling")] public int ThroughputTargetPercent { get; set; } = 80;
    [Category("3. Scaling")] public int ReductionDelayHours { get; set; } = 168;
    [Category("4. Balance")] public bool BalanceProfiles { get; set; }
    [Category("4. Balance"), Description("For live switches, confirm external protection across all sign-in paths plus existing AVD drain.")] public bool ExternalProtectionConfirmed { get; set; }
    [Category("4. Balance")] public ScheduleMode Schedule { get; set; } = ScheduleMode.Scheduled;
    [Category("4. Balance")] public string TimeZone { get; set; } = TimeZoneInfo.Local.Id;
    [Category("4. Balance")] public string[] SkipDates { get; set; } = [];
    [Category("4. Balance")] public int BatchSize { get; set; } = 4;
    [Category("4. Balance")] public int CopyMiBs { get; set; } = 32;
    [Category("4. Balance")] public int StageHours { get; set; } = 12;
    [Category("4. Balance")] public int SnapshotReserve { get; set; } = 10;
    [Category("5. Pool optimization")] public bool OptimizePools { get; set; }
    [Category("5. Pool optimization")] public bool CreatePools { get; set; }
    [Category("5. Pool optimization")] public bool StartBeforeRetirementApproval { get; set; }
    [Category("5. Pool optimization")] public int UnusedPoolHours { get; set; } = 24;
    [Category("5. Pool optimization"), Description("Exact pool UUIDs explicitly approved for retirement once empty.")] public string[] RetirementApprovals { get; set; } = [];
    public Window Window() => new(Days, TimeOnly.Parse(LocalStart), TimeOnly.Parse(LocalEnd), TimeZone,
        SkipDates.Select(d => DateOnly.ParseExact(d, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)).ToArray());
    public Timing Timing() => Customize ? new(HistoryDays, GapPoints, Reviews, HoldDays) : Balancer.Timing.For(Preset);
    public string Version() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
    public Dictionary<string, (string Path, Targets Target)> Mappings()
    {
        var result = new Dictionary<string, (string, Targets)>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in Paths)
        {
            var parts = line.Split('|', StringSplitOptions.TrimEntries);
            int Value(int n, int value) => parts.Length <= n || parts[n] == "" ? value : int.Parse(parts[n]);
            var t = new Targets(Value(2, TotalProfiles), Value(3, PeakConcurrent));
            if (parts.Length is < 2 or > 4 || !Publication.ValidPath(parts[1]) || t.Profiles < 1 || t.Concurrent < 1 ||
               !Pools.Any(p => parts[0].StartsWith(p + "/volumes/", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Invalid volume mapping");
            result.Add(parts[0], (parts[1], t));
        }
        return result;
    }
    public void Validate()
    {
        if(HoldFinalOrder && (BalanceProfiles || this.Sources().Length!=0))
            throw new InvalidDataException("Resume ranking before enabling profile balancing.");
        if (!Enum.IsDefined(Pricing) || !Regex.IsMatch(Scope, @"^[a-zA-Z0-9_-]{1,64}$") || ReportGraceMinutes is < 5 or > 1440 ||
            TotalProfiles < 1 || PeakConcurrent < 1 || Percentile is < 1 or > 100 || HistoryDays is < 1 or > 90 ||
            GapPoints < 1 || Reviews < 1 || HoldDays < 0 || SnapshotDays < 1 || KeepOriginalDays < 1 ||
            MaxPoolCount < 0 || MaxTotalTiB < 0 || MaxFlexibleMiBs < 0 ||
            !TimeOnly.TryParse(LocalStart, out _) || !TimeOnly.TryParse(LocalEnd, out _) ||
            MinimumVolumeGiB < 50 || MinimumVolumeMiBs < 1 || MaximumVolumeGiB is < 0 or > 102400 ||
            MaximumVolumeMiBs is < 0 or > 4500 || MaximumPoolTiB is < 0 or > 2048 || MaximumPoolMiBs < 0 ||
            ReserveGiB < 0 || ReserveMiBs < 0 || CapacityTargetPercent is < 10 or > 95 || ThroughputTargetPercent is < 10 or > 95 ||
            BatchSize is < 1 or > 50 || CopyMiBs is < 1 or > 4500 || StageHours is < 1 or > 168 || SnapshotReserve is < 1 or > 250 ||
            ReductionDelayHours is < 24 or > 8760 || UnusedPoolHours is < 1 or > 8760 || RetirementApprovals.Any(id => !Guid.TryParse(id, out _)))
            throw new InvalidDataException("Check storage limits and times.");
        _ = Window().Contains(DateTimeOffset.UtcNow);
        if (EnableStorageWrites && (Pools.Length == 0 ||
            Capacity == Mode.Automatic && MaximumVolumeGiB < MinimumVolumeGiB ||
            Throughput == Mode.Automatic && MaximumVolumeMiBs < MinimumVolumeMiBs ||
            (ResizePools || OptimizePools) && (MaxPoolCount < 1 || MaxTotalTiB < 1 || MaximumPoolTiB < 1 || MaximumPoolMiBs < 1) ||
            BalanceProfiles && (Placement != Mode.Automatic || Schedule == ScheduleMode.Scheduled && Days.Length == 0)))
            throw new InvalidDataException("Set scope, absolute limits and a balance schedule before enabling writes.");
        const string root = @"^/subscriptions/[\da-f-]{36}/resourceGroups/[\w.()-]+/providers/";
        bool Valid(string id, string resource) => Regex.IsMatch(id, root + resource + "$", RegexOptions.IgnoreCase);
        const string anf = @"Microsoft\.NetApp/netAppAccounts/[\w.-]+";
        if (Accounts.Any(a => !Valid(a, anf)) || Pools.Any(a => !Valid(a, anf + @"/capacityPools/[\w.-]+")) ||
            HostPools.Any(h => !Valid(h, @"Microsoft\.DesktopVirtualization/hostPools/[\w.-]+")) ||
            Computers.Any(h => !Regex.IsMatch(h, @"^[\w.-]+\\[\w-]+\$$")) ||
            Computers.Select(Short).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Computers.Length)
            throw new InvalidDataException("Invalid Azure scope or ambiguous computer name");
        var map = Mappings();
        Drain.Validate(this,map.Values.Select(v=>v.Path).ToArray());
        if (map.Values.Select(v => v.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != map.Count)
            throw new InvalidDataException("Duplicate SMB roots");
        if (Placement == Mode.Automatic && (Pools.Length == 0 || map.Count == 0 || Computers.Length == 0 || HostPools.Length == 0))
            throw new InvalidDataException("Automatic publication requires verified scope, hosts and mappings.");
    }
    public static string Short(string account) => account.Split('\\').Last().TrimEnd('$').ToUpperInvariant();
}
