using System.Net;
using System.Text.Json.Nodes;
using Balancer;

static class LabChecks
{
    const string Sub = "11111111-1111-1111-1111-111111111111";
    const string Root = "/subscriptions/" + Sub + "/resourceGroups/lab/providers/";
    const string Account = Root + "Microsoft.NetApp/netAppAccounts/acct";
    const string Pool = Account + "/capacityPools/p1";
    const string Host = Root + "Microsoft.DesktopVirtualization/hostPools/hp";
    sealed class Fake : HttpMessageHandler
    {
        public bool Denied;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (request.Method != HttpMethod.Get) throw new Exception("Read only");
            var path = uri.AbsolutePath;
            var arm = uri.Host == "management.azure.com";
            if (arm != (request.Headers.Authorization != null)) throw new Exception("Unexpected credentials");
            if (Denied && path.EndsWith("/userSessions")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            string List(string id) => "{\"value\":[{\"id\":\""+id+"\"}]}";
            string json = path switch
            {
                "/metadata/instance/compute" => "{\"subscriptionId\":\""+Sub+"\"}",
                "/metadata/identity/oauth2/token" => "{\"access_token\":\"synthetic\"}",
                Root + "Microsoft.NetApp/netAppAccounts" => List(Account),
                Root + "Microsoft.DesktopVirtualization/hostPools" => List(Host),
                Account + "/capacityPools" => List(Pool),
                Host + "/sessionHosts" or Host + "/userSessions" => "{\"value\":[]}",
                Pool => "{}",
                Pool + "/volumes" => "{\"value\":[{\"id\":\""+Pool+"/volumes/v1\",\"properties\":{\"protocolTypes\":[\"CIFS\"],\"creationToken\":\"profiles\",\"mountTargets\":[{\"smbServerFqdn\":\"anf.lab.example.\"}]}}]}",
                _ => throw new Exception(path)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
    sealed class MetricsFake : HttpMessageHandler
    {
        public int Calls;
        public bool ReturnEmptyTimeseries;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var ts = DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O");
            string Ts(string name, string val) => ReturnEmptyTimeseries && name == "ReadThroughput"
                ? "{\"name\":{\"value\":\"" + name + "\"},\"timeseries\":[]}"
                : "{\"name\":{\"value\":\"" + name + "\"},\"timeseries\":[{\"data\":[{\"timeStamp\":\"" + ts + "\",\"average\":" + val + "}]}]}";
            var json = "{\"value\":[" +
                Ts("ReadThroughput", "1048576") + "," +
                Ts("WriteThroughput", "1048576") + "," +
                Ts("VolumeLogicalSize", "1073741824") + "," +
                Ts("VolumeConsumedSizePercentage", "2") + "]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
    public static async Task Run(Action<bool,string> check)
    {
        var fake = new Fake();
        using var az = new Azure(fake);
        var result = await az.Discover("lab",default);
        check(result.Pools.Single() == Pool && result.Hosts.Single() == Host,"Lab inventory scoped to resource group");
        var row = (await az.Review(result.Pools,result.Hosts,default)).Single();
        check(row.Root == @"\\anf.lab.example\profiles","Mount target and token produce UNC");
        var o = LabScope.Draft([Pool],[Host],[(row,row.Root),(row with { Id = Pool+"/volumes/v2" },null)]);
        check(o.Paths.Length == 1 && o.ExcludedVolumeIds.Length == 1 && LabScope.Safe(o),"Wizard saves explicit exclusions and safe draft");
        foreach (var bad in new Options[] { new(){EnableStorageWrites=true},new(){Placement=Mode.Automatic},new(){BalanceProfiles=true},new(){CreatePools=true},new(){Throughput=Mode.Automatic} })
            check(!LabScope.Safe(bad),"Local discovery blocks unsafe setting");
        foreach (var bad in new[] { @"\\anf.lab.example\wrong", @"\\anf.lab.example\profiles\sub", "" })
        {
            try { LabScope.Draft([Pool],[Host],[(row,bad)]); throw new Exception("Unexpected mapping"); }
            catch (InvalidDataException) { check(true,"Invalid mapping rejected"); }
        }
        var sample = JsonNode.Parse("""{"id":"x","properties":{"protocolTypes":["CIFS"],"creationToken":"profiles","mountTargets":[]}}""")!;
        check(LabScope.Suggest(sample).Root == null, "No invented DNS name");
        sample["properties"]!["mountTargets"] = JsonNode.Parse("""[{"smbServerFqdn":"a.lab"},{"smbServerFqdn":"b.lab"}]""");
        check(LabScope.Suggest(sample).Root == null, "Ambiguous target needs review");
        fake.Denied = true;
        try { await az.Review([Pool],[Host],default); throw new Exception("Missing permissions ignored"); }
        catch (HttpRequestException e) { check(e.StatusCode == HttpStatusCode.Forbidden,"Denied session read blocks draft"); }
        var mf = new MetricsFake();
        using var maz = new Azure(mf);
        var volId = Pool + "/volumes/young";
        var (used, hist) = await maz.Metrics(volId, 50, 28, 0, "synthetic", default);
        int firstCalls = mf.Calls;
        check(used >= 1 && hist.Length == 1 && firstCalls == 4, "Young volume initial 28d backfill uses 4 bounded queries");
        mf.Calls = 0;
        _ = await maz.Metrics(volId, 50, 28, 0, "synthetic", default);
        check(mf.Calls == 1, "Young volume skips repeated 28d backfill on subsequent scans");
        mf.ReturnEmptyTimeseries = true;
        try { await maz.Metrics(volId, 50, 28, 0, "synthetic", default); throw new Exception("Expected stale metrics"); }
        catch (InvalidDataException) { check(true, "Empty timeseries handled without ArgumentOutOfRangeException"); }
    }
}
