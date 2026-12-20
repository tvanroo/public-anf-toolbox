using System.Text.Json.Nodes;

namespace Balancer;

internal record ShareChoice(string Id, string Token, string? Root, bool Smb);
internal record LabCatalog(string[] Pools, string[] Hosts, string[] Checks);
internal static class LabScope
{
    public static bool Safe(Options o) => !o.EnableStorageWrites && !o.AllowPaidGrowth && !o.BalanceProfiles &&
        !o.ResizePools && !o.OptimizePools && !o.CreatePools && !o.AllowReductions && !o.BatchSnapshots &&
        o.Placement != Mode.Automatic && o.Capacity != Mode.Automatic && o.Throughput != Mode.Automatic;

    public static ShareChoice Suggest(JsonNode volume)
    {
        var props = volume["properties"]!;
        var smb = props["protocolTypes"]!.AsArray().Any(x => x?.ToString() == "CIFS");
        var token = props["creationToken"]?.ToString() ?? "";
        var names = (props["mountTargets"]?.AsArray() ?? []).Select(x => x?["smbServerFqdn"]?.ToString()?.TrimEnd('.'))
            .Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var server = names.Length == 1 ? names[0] : null;
        var unc = $@"\\{server}\{token}";
        bool known = smb && server != null && server.Contains('.') && Uri.CheckHostName(server) == UriHostNameType.Dns &&
            !token.Contains('\\') && Publication.ValidPath(unc);
        return new(volume["id"]!.ToString(), token, known ? unc : null, smb);
    }

    public static Options Draft(string[] pools, string[] hosts, IEnumerable<(ShareChoice Share, string? Path)> choices)
    {
        var rows = choices.ToArray();
        if (hosts.Length == 0 || pools.Length == 0 || !rows.Any(r => r.Path != null))
            throw new InvalidDataException("Choose a host pool, a capacity pool and at least one SMB volume.");
        foreach (var (share, path) in rows)
            if (path != null && (!share.Smb || !Publication.ValidPath(path) || path.Split('\\').Length != 4 ||
                !path.Split('\\')[3].Equals(share.Token, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Check the SMB mount path for " + share.Id.Split('/').Last());
        var draft = new Options { Scope = "pilot", Pools = pools, HostPools = hosts,
            Paths = rows.Where(r => r.Path != null).Select(r => r.Share.Id + " | " + r.Path).ToArray(),
            ExcludedVolumeIds = rows.Where(r => r.Path == null).Select(r => r.Share.Id).ToArray() };
        draft.Validate();
        return draft;
    }
}

internal sealed partial class Azure
{
    public async Task<LabCatalog> Discover(string scope, CancellationToken ct)
    {
        var vm = await Get("http://169.254.169.254/metadata/instance/compute?api-version=2021-02-01", null, ct);
        var sub = Guid.Parse(Text(vm, "subscriptionId"));
        string root = "/subscriptions/" + sub;
        if (scope.Length > 0)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(scope, @"^[-\w.()]{1,90}$") || scope.EndsWith('.'))
                throw new InvalidDataException("Enter a resource group name or leave it empty.");
            root += "/resourceGroups/" + scope;
        }
        var token = await Token(ct);
        var notes = new List<string> { "VM managed identity token obtained. Scope " + root };
        var pools = new List<string>();
        var hosts = new List<string>();
        async Task<List<JsonNode>> Read(string id, string version)
        {
            try { return await List(id, version, token, ct); }
            catch (HttpRequestException e)
            {
                notes.Add($"Check Reader and network access ({e.StatusCode}) {id}");
                return [];
            }
        }
        foreach (var account in await Read(root + "/providers/Microsoft.NetApp/netAppAccounts", Anf))
            foreach (var pool in await Read(Text(account, "id") + "/capacityPools", Anf))
                pools.Add(Text(pool, "id"));
        foreach (var host in await Read(root + "/providers/Microsoft.DesktopVirtualization/hostPools", Avd))
            hosts.Add(Text(host, "id"));
        return new(pools.ToArray(), hosts.ToArray(), notes.ToArray());
    }

    public async Task<ShareChoice[]> Review(string[] pools, string[] hosts, CancellationToken ct)
    {
        new Options { Pools = pools, HostPools = hosts }.Validate();
        var token = await Token(ct);
        foreach (var host in hosts)
        {
            await List(host + "/sessionHosts", Avd, token, ct);
            await List(host + "/userSessions", Avd, token, ct);
        }
        var rows = new List<ShareChoice>();
        foreach (var pool in pools)
        {
            await Get(Arm + pool + "?api-version=" + Anf, token, ct);
            foreach (var v in await List(pool + "/volumes", Anf, token, ct)) rows.Add(LabScope.Suggest(v));
        }
        return rows.ToArray();
    }
}
