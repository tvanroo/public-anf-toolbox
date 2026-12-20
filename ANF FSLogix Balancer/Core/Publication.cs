using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Balancer;

public sealed record Publication(string Scope, long Revision, string[] Paths, DateTimeOffset Published, int Schema = 1)
{
    // Authorize one precise transition. Stale hosts and locally added paths fail closed.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousOrder { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Retired { get; init; }

    public bool AllowsRemoval(string[] old) =>
        Retired is { Length: > 0 } && PreviousOrder == Digest(old) &&
        old.Except(Paths,StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(Retired) &&
        old.Where(p=>!Retired.Contains(p,StringComparer.OrdinalIgnoreCase)).SequenceEqual(Paths,StringComparer.OrdinalIgnoreCase);

    public static string Digest(IEnumerable<string> paths) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\0', paths.Select(p => p.ToUpperInvariant())))));

    public static bool ValidPath(string path) =>
        Regex.IsMatch(path, @"^\\\\[a-zA-Z0-9][a-zA-Z0-9.-]*\\[a-zA-Z0-9_$-][a-zA-Z0-9_$ .-]*(\\[a-zA-Z0-9_$-][a-zA-Z0-9_$ .-]*)*$")
        && path.Split('\\').All(s => !s.EndsWith('.') && !s.EndsWith(' '));

    public static bool Approved(string path, string root)
    {
        if (Regex.IsMatch(root, @"^\\\\[a-zA-Z0-9][a-zA-Z0-9.-]*$"))
            return path.StartsWith(root + @"\", StringComparison.OrdinalIgnoreCase);
        return ValidPath(root) && (path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(root + @"\", StringComparison.OrdinalIgnoreCase));
    }

    public void Validate(string scope, string[] roots, long floor, string previous)
    {
        if (Retired != null && (Retired.Length is 0 or >512 || PreviousOrder != Digest(Paths.Concat(Retired)) ||
            Retired.Any(p=>!ValidPath(p)) || Paths.Concat(Retired).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=Paths.Length+Retired.Length) ||
            Schema != 1 || Scope != scope || Revision <= 0 || Revision < floor ||
            Paths is not { Length: > 0 and <= 512 } || Paths.Sum(p => p.Length + 1) > 32000 ||
            Paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Paths.Length ||
            Paths.Any(p => !ValidPath(p) || !roots.Any(r => Approved(p, r))) ||
            Revision == floor && Digest(Paths) != previous)
            throw new InvalidDataException("Invalid list, path, scope, version or revision");
    }

    public string Sign(RSA key)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(this, SyncJson.Default.Publication);
        return Convert.ToBase64String(payload) + "." + Convert.ToBase64String(
            key.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
    }

    public static Publication Verify(string message, string publicKey, string scope, string[] roots, long floor, string previous)
    {
        string[] parts = message.Split('.');
        using var key = RSA.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
        if (parts.Length != 2 || key.KeySize < 2048) throw new InvalidDataException();
        byte[] body = Convert.FromBase64String(parts[0]);
        if (!key.VerifyData(body, Convert.FromBase64String(parts[1]), HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new CryptographicException();
        var policy = JsonSerializer.Deserialize(body, SyncJson.Default.Publication) ?? throw new InvalidDataException();
        policy.Validate(scope, roots, floor, previous);
        return policy;
    }
}

// A successful download is not an application receipt. Send only the ordered local registry hash.
public sealed record Receipt(long Revision, string Digest, string Result, DateTimeOffset At);
public sealed record HostConfig(string Endpoint, string Scope, string PublicKey, string[] Roots, string? LeafSha256 = null,
    string[]? Audience = null, bool AuditOnly = false, string? Deployment = null)
{
    public static string Identity(string endpoint, string scope, string publicKey, string[] paths) =>
        Publication.Digest([endpoint, scope, Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(publicKey))), .. paths]);
}
public static class Sync
{
    public static string? Prerequisite(bool profilesEnabled, bool hasCloudCache, bool serviceRunning) =>
        hasCloudCache ? "cloudcache" : !profilesEnabled ? "disabled" : !serviceRunning ? "service" : null;

    public static Receipt Apply(Publication policy, Func<string[]?> read, Action<string[]> set, DateTimeOffset now)
    {
        var old = read();
        if (old != null && old.Except(policy.Paths, StringComparer.OrdinalIgnoreCase).Any() && !policy.AllowsRemoval(old))
            throw new InvalidOperationException("Refusing to drop an existing search path");
        bool changed = old == null || !old.SequenceEqual(policy.Paths, StringComparer.OrdinalIgnoreCase);
        if (changed) set(policy.Paths);
        var observed = read();
        var digest = observed == null ? "-" : Publication.Digest(observed);
        return new(policy.Revision, digest, digest != Publication.Digest(policy.Paths) ? "mismatch" :
            changed ? "repaired" : "verified", now);
    }
}
[JsonSerializable(typeof(Publication))]
[JsonSerializable(typeof(Receipt))]
[JsonSerializable(typeof(HostConfig))]
public partial class SyncJson : JsonSerializerContext { }

// Optional inventory alongside the normal digest. Never truncate a path list.
public static class LocationReport
{
    const int Limit=6000;
    public static string Pack(string[] paths)
    {
        if(paths.Length is 0 or >512 || paths.Any(p=>p.Length>1024 || p.Any(char.IsControl) || !Publication.ValidPath(p.TrimEnd('\\')))) return "-";
        var text=string.Join('\n',paths);
        if(text.Length>Limit)return "-";
        var header=Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        return header.Length<=Limit ? header : "-";
    }
    public static string[] Unpack(string? value)
    {
        if(value==null || value.Length is 0 or >Limit || value=="-")return [];
        try
        {
            var paths=Encoding.UTF8.GetString(Convert.FromBase64String(value)).Split('\n');
            return Pack(paths)==value ? paths : [];
        }
        catch(FormatException){return [];}
    }
}
