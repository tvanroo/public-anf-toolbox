using Balancer;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;
using System.Diagnostics;
using System.ServiceProcess;
using System.Text.Json;

const string path = @"SOFTWARE\FSLogix\Profiles", name = "VHDLocations";
const string state = @"SOFTWARE\ANFProfileSync";
using var mutex = new Mutex(true, @"Global\ANFProfileSync", out bool created);
if (!created) return 0;
using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
string[]? Read()
{
    using var k = machine.OpenSubKey(path);
    var value = k?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    return value switch
    {
        null => null,
        string[] paths => paths,
        string paths => paths.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        _ => throw new InvalidDataException("Unrecognized registry value")
    };
}
static void Log(string msg, int id)
{
    try { EventLog.WriteEntry("ANFProfileSync", msg, EventLogEntryType.Warning, id); }
    catch { Console.Error.WriteLine(msg); }
}
try
{
    var c = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "host.json")), SyncJson.Default.HostConfig)!;
    var uri = new Uri(c.Endpoint);
    if (uri.Scheme != "https" || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "") throw new InvalidDataException();
    if (c.Audience != null && !c.Audience.Any(x => x.Split('\\').Last().Equals(Environment.MachineName+"$", StringComparison.OrdinalIgnoreCase)))
        throw new InvalidDataException("Outside policy audience");
    var handler = new HttpClientHandler { AllowAutoRedirect = false, UseDefaultCredentials = true, UseProxy = false };
    if (c.LeafSha256 is { } pin)
        handler.ServerCertificateCustomValidationCallback = (_, cert, chain, errors) =>
            cert != null && cert.GetCertHashString(HashAlgorithmName.SHA256) == pin &&
            cert.NotBefore <= DateTime.Now && cert.NotAfter > DateTime.Now &&
            (errors == SslPolicyErrors.None || (errors == SslPolicyErrors.RemoteCertificateChainErrors &&
              cert.Subject == cert.Issuer && chain != null && chain.ChainStatus.Length > 0 &&
              chain.ChainStatus.All(s => s.Status == X509ChainStatusFlags.UntrustedRoot)));
    using var http = new HttpClient(handler)
    { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 256 * 1024 };
    if (c.AuditOnly)
    {
        using var k = machine.OpenSubKey(path);
        using var svc = new ServiceController("frxsvc");
        var problem = Sync.Prerequisite(k?.GetValue("Enabled") is 1, k?.GetValue("CCDLocations") != null,
            svc.Status == ServiceControllerStatus.Running);
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Add("X-ANF-Probe", c.Deployment ?? throw new InvalidDataException());
        var observed=problem==null ? Read() ?? [] : Array.Empty<string>();
        req.Headers.Add("X-ANF-Order", problem ?? Publication.Digest(observed));
        req.Headers.Add("X-ANF-Locations",LocationReport.Pack(observed));
        using var result = await http.SendAsync(req);
        if (result.StatusCode != System.Net.HttpStatusCode.NoContent)
        {
            Log($"Pilot {c.Deployment} failed. HTTP {(int)result.StatusCode}. Check DNS, TLS, computer scope and path order. Prerequisite={problem ?? "OK"}. Registry unchanged.",4214);
            return 1;
        }
        EventLog.WriteEntry("ANFProfileSync", $"Pilot {c.Deployment} verified against {uri.Host}. Registry unchanged.",EventLogEntryType.Information,1110);
        return 0;
    }
    using var st = machine.CreateSubKey(state);
    string key = "Last-" + c.Scope;
    var last = st.GetValue(key) is string json ? JsonSerializer.Deserialize(json, SyncJson.Default.Receipt) : null;
    async Task<string> Get(Receipt? report)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        try { req.Headers.Add("X-ANF-Locations",LocationReport.Pack(Read()??[])); }
        catch(IOException) { req.Headers.Add("X-ANF-Locations","-"); }
        if (report != null)
            req.Headers.Add("X-ANF-Observed", $"{report.Revision}/{report.Digest}/{report.Result}");
        using var res = await http.SendAsync(req);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsStringAsync();
    }
    for (int retry = 0; retry < 3; retry++)
    {
        try
        {
            var message = await Get(null);
            Receipt status;
            try
            {
                var pub = Publication.Verify(message, c.PublicKey, c.Scope, c.Roots, last?.Revision ?? 0, last?.Digest ?? "");
                using var settings = machine.OpenSubKey(path);
                bool running;
                try
                {
                    using var service = new ServiceController("frxsvc");
                    running = service.Status == ServiceControllerStatus.Running;
                }
                catch (InvalidOperationException) { running = false; }
                var problem = Sync.Prerequisite(settings?.GetValue("Enabled") is 1,
                    settings?.GetValue("CCDLocations") != null, running);
                if (problem != null)
                {
                    await Get(new(pub.Revision, "-", problem, DateTimeOffset.UtcNow));
                    Log($"Host precondition failed: {problem}. Registry unchanged.", problem switch { "cloudcache" => 4207, "service" => 4208, _ => 4206 });
                    return 1;
                }
                status = Sync.Apply(pub, Read, paths =>
                {
                    using var k = machine.CreateSubKey(path);
                    k.SetValue(name, paths, RegistryValueKind.MultiString);
                }, DateTimeOffset.UtcNow);
                if (status.Result != "mismatch")
                {
                    st.SetValue(key, JsonSerializer.Serialize(status, SyncJson.Default.Receipt));
                    last = status;
                }
            }
            catch
            {
                try { await Get(new(last?.Revision ?? 0, "-", "error", DateTimeOffset.UtcNow)); } catch { }
                throw;
            }
            await Get(status);
            if (status.Result == "mismatch") throw new InvalidDataException();
            return 0;
        }
        catch (Exception e) when (retry < 2 && e is HttpRequestException or TaskCanceledException)
        {
            await Task.Delay(TimeSpan.FromSeconds((1 << retry) + Random.Shared.Next(3)));
        }
    }
}
catch (Exception e) { Log($"Policy or confirmation failed ({e.GetType().Name}). Verify local FSLogix configuration and endpoint.", 4203); }
return 1;
