using System.Security.Cryptography;
using System.Text;
namespace Balancer;

public record Window(DayOfWeek[] Days, TimeOnly Start, TimeOnly End, string Zone, DateOnly[] Skip)
{
    public bool Contains(DateTimeOffset instant)
    {
        var t = TimeZoneInfo.ConvertTime(instant, TimeZoneInfo.FindSystemTimeZoneById(Zone));
        var day = DateOnly.FromDateTime(t.Date);
        var clock = TimeOnly.FromDateTime(t.DateTime);
        if (Start > End && clock < End) day = day.AddDays(-1);
        return Days.Contains(day.DayOfWeek) && !Skip.Contains(day) && clock.IsBetween(Start, End);
    }
}
public enum Original { RemoveAfterVerification, Timed, Review }
public enum BalanceState { Planned, Staging, Staged, Invalid, Protected, Published, Verified, Cleanup, Complete, NeedsReview }
public record Evidence(bool Offline, bool Unchanged, bool Matches, bool Protected, bool SingleWriter,
    bool SnapshotRequired, bool SnapshotVerified, bool PrivateStage, bool OriginalSafe, bool KnownOwnership);
public static class Balance
{
    public static BalanceState Advance(BalanceState state, Evidence e)
    {
        if (!e.KnownOwnership) return BalanceState.NeedsReview;
        bool safe = e.Offline && e.Unchanged && e.OriginalSafe;
        bool protectedCopy = safe && e.Matches && e.Protected && (!e.SnapshotRequired || e.SnapshotVerified);
        return state switch
        {
            BalanceState.Planned when safe => BalanceState.Staging,
            BalanceState.Staging when safe && e.PrivateStage && e.Matches => BalanceState.Staged,
            BalanceState.Staged when protectedCopy && e.PrivateStage => BalanceState.Protected,
            BalanceState.Staged when safe && e.PrivateStage && e.Matches => state,
            BalanceState.Staging or BalanceState.Staged => BalanceState.Invalid,
            BalanceState.Protected when protectedCopy => BalanceState.Published,
            BalanceState.Published when protectedCopy && e.SingleWriter => BalanceState.Verified,
            BalanceState.Protected or BalanceState.Published => BalanceState.NeedsReview,
            _ => state
        };
    }
    public static bool CanDiscard(BalanceState state, Evidence e) => state == BalanceState.Invalid && e.PrivateStage &&
        e.OriginalSafe && e.KnownOwnership;
    public static bool CanRemoveOriginal(BalanceState state, Evidence e, Original policy, DateTimeOffset? expiry, DateTimeOffset now) =>
        state == BalanceState.Verified && e is { SingleWriter: true, Unchanged: true, OriginalSafe: true, KnownOwnership: true, Matches: true } &&
        (!e.SnapshotRequired || e.SnapshotVerified) &&
        (policy == Original.RemoveAfterVerification || policy == Original.Timed && expiry <= now);
}
public record RecoveryPoint(string PoolVolumeId, string SnapshotId, string Batch, DateTimeOffset Expiry)
{
    public bool CanExpire(string currentVolume, string currentSnapshot, bool recovering, DateTimeOffset now) =>
        !recovering && now >= Expiry && !string.IsNullOrWhiteSpace(Batch) && Guid.TryParse(SnapshotId, out _) &&
        currentVolume == PoolVolumeId && SnapshotId == currentSnapshot;
}
public record Entry(string Relative, bool Directory, long Size, string Sha256, string Security);
public static class Manifest
{
    // Recovery probe for a customer-owned lab fixture. A real switch also needs stream and handle evidence.
    public static Entry[] Inspect(string root, Func<FileSystemInfo, string> security)
    {
        var items = new List<Entry>();
        void Visit(FileSystemInfo entry)
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Unexpected reparse point");
            var acl = security(entry);
            if (string.IsNullOrEmpty(acl)) throw new InvalidDataException("Security evidence unavailable");
            string rel = Path.GetRelativePath(root, entry.FullName);
            if (entry is DirectoryInfo dir)
            {
                items.Add(new(rel, true, 0, "", acl));
                foreach (var child in dir.EnumerateFileSystemInfos()) Visit(child);
            }
            else
            {
                using var s = new FileStream(entry.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                items.Add(new(rel, false, s.Length, Convert.ToHexString(SHA256.HashData(s)), acl));
            }
        }
        Visit(new DirectoryInfo(root));
        return items.OrderBy(i => i.Relative, StringComparer.Ordinal).ToArray();
    }
}
