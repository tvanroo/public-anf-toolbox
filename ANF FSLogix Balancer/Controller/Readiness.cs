using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;

namespace Balancer;

internal sealed partial class Azure
{
    public async Task<string[]> CheckAccess(Options o, Bootstrap boot, CancellationToken ct)
    {
        var identity = WindowsIdentity.GetCurrent().Name;
        var sam = identity.Split('\\').Last();
        var rows = new List<string> { $"Running service logon verified for {identity}. Check effective Log on as a service policy after GPO changes." };
        async Task Check(string name, Func<Task<string>> read)
        {
            try { rows.Add(name + "  " + await read()); }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                rows.Add($"Review {name}  {e.GetType().Name}  {((e as HttpRequestException)?.StatusCode)}");
            }
        }
        await Check("HTTPS", () => {
            using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly);
            using var cert = store.Certificates.Find(X509FindType.FindByThumbprint,boot.Thumbprint,false).Single();
            using var key = cert.GetRSAPrivateKey()!;
            var data = RandomNumberGenerator.GetBytes(32);
            var signature = key.SignData(data,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            if (!cert.MatchesHostname(new Uri(boot.Endpoint).Host) || cert.NotBefore>DateTime.Now ||
                cert.NotAfter<DateTime.Now.AddDays(30) || !key.VerifyData(data,signature,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1))
                return Task.FromResult("Review name, validity and private key access");
            return Task.FromResult($"Name and private key verified through {cert.NotAfter:d}");
        });
        foreach (var m in o.Mappings().Values)
        {
            await Check(m.Path, () => Task.Run(() => {
                var dir = new DirectoryInfo(m.Path);
                _ = dir.EnumerateFileSystemInfos().FirstOrDefault();
                _ = dir.GetAccessControl();
                try { _ = dir.GetAccessControl(AccessControlSections.All); }
                catch { return "List and ACL read OK. Check audit ACL rights before balancing."; }
                return "List, owner and ACL read OK. Copy and restore untested.";
            },ct).WaitAsync(ct));
        }
        var token = "";
        await Check("Managed identity",async () => {
            token = await Token(ct);
            if (token.Length==0) throw new InvalidOperationException();
            return "ARM token acquired";
        });
        if (token.Length==0) return rows.ToArray();
        var domain = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().DomainName;
        foreach(var id in o.Accounts.Concat(o.Pools.Select(p=>p[..p.LastIndexOf("/capacityPools/",StringComparison.OrdinalIgnoreCase)]))
            .Concat(o.Mappings().Keys.Select(v=>v[..v.LastIndexOf("/capacityPools/",StringComparison.OrdinalIgnoreCase)]))
            .Distinct(StringComparer.OrdinalIgnoreCase))
            await Check(id.Split('/').Last(),async () => {
                var account = await Get(Arm+id+"?api-version="+Anf,token,ct);
                var ad = account["properties"]!["activeDirectories"]!.AsArray().Single(d=>Eq(Text(d,"domain"),domain));
                var listed = ad!["administrators"]?.AsArray().Any(a=>Eq(a!.ToString(),sam))==true;
                return $"{domain}  {Text(ad,"status")}  Administrators  "+(listed ? sam+" listed" : $"Review {sam} in AD connections. Group rights unverified.");
            });
        if (o.HostPools.Length==0) rows.Add("Select an AVD host pool to check session visibility.");
        foreach(var pool in o.HostPools)
            await Check("AVD "+pool.Split('/').Last(),async () => {
                var hosts=await List(pool+"/sessionHosts",Avd,token,ct);
                var sessions=await List(pool+"/userSessions",Avd,token,ct);
                return $"{hosts.Count} hosts, {hosts.Count(h=>Text(h["properties"],"status")=="Available")} available, {sessions.Count} sessions, {sessions.Count(s=>Text(s["properties"],"sessionState")=="Active")} active";
            });
        return rows.ToArray();
    }
}
