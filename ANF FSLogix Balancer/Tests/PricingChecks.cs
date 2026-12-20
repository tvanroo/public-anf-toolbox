using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text;
namespace Balancer;

static class PricingChecks
{
    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.Parse("2026-09-01T12:00:00Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }
    sealed class Transport(string json) : HttpMessageHandler
    {
        public string Body = json;
        public int Cards, Azure;
        public bool Conditional, FailAzure, Disagree, Missing;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Mime = "application/json";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.Headers.Authorization != null || req.Headers.Contains("Cookie") || req.Headers.Contains("Metadata") || req.Method != HttpMethod.Get)
                throw new Exception("Private data in public request");
            if (req.RequestUri!.Host == "prices.azure.com")
            {
                Azure++;
                if (FailAzure) throw new HttpRequestException();
                var items = new Dictionary<string, decimal>{{"Standard Capacity",Disagree ? .00021m : .0002m},
                    {"Premium Capacity",.0004m},{"Ultra Capacity",.0006m},{"Flexible Service Level Capacity",.00015m},
                    {"Flexible Service Level Throughput MiBps",.003m}};
                if (Missing) items.Remove("Ultra Capacity");
                var rows = items.Select(m => new
                {
                    armRegionName = "eastus",
                    currencyCode = "USD",
                    type = "Consumption",
                    productName = "Azure NetApp Files",
                    meterName = m.Key,
                    unitOfMeasure = m.Key.EndsWith("MiBps") ? "1/Hour" : "1 GiB/Hour",
                    retailPrice = m.Value
                });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { Items = rows }, options: new JsonSerializerOptions()) });
            }
            if (req.RequestUri.AbsoluteUri != "https://storagecosts.cloud/api/v1/rates/anf/eastus.json") throw new Exception("Unexpected public URL");
            Cards++;
            Conditional = req.Headers.IfNoneMatch.Any(t => t.Tag == "\"v1\"");
            var result = new HttpResponseMessage(Status) { Content = new StringContent(Body, Encoding.UTF8, Mime) };
            result.Headers.ETag = new("\"v1\"");
            return Task.FromResult(result);
        }
    }

    public static async Task Run(Action<bool, string> check)
    {
        var clock = new Clock();
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "eastus.example.json"));
        var source = PricingSource.StorageCosts;
        var options = new Options();
        var parsed = RateCard.Parse(Encoding.UTF8.GetBytes(json), "eastus", clock.Now);
        check(parsed.Meters.Count == 5 && !parsed.Verified, "fixture requires all five meters and starts unverified");
        var transport = new Transport(json);
        using var client = new RegionalPricing(transport, clock);
        var quote = await client.Get("eastus", source, default);
        check(quote.Book?.Usable(options, clock.Now) == true && quote.Warning == null, "contract fixture verified against independent Azure retail data");
        check(quote.Book!.Hourly(new(Tier.Premium, 2, 128)) == .8192m, "hourly capacity units");
        check(quote.Book.Hourly(new(Tier.Flexible, 2, 256)) == .6912m, "Flexible throughput baseline once per pool");
        await client.Get("eastus", source, default);
        check(transport.Cards == 1 && transport.Azure == 1, "regional cache shared across pools");
        transport.Status = HttpStatusCode.NotModified;
        clock.Now = clock.Now.AddMinutes(16);
        var second = await client.Get("eastus", source, default);
        check(transport.Conditional && second.Book!.Checked == quote.Book.Checked && second.Book.Verified, "304 retains original observation");
        clock.Now = clock.Now.AddDays(1);
        var stale = await client.Get("eastus", source, default);
        check(!transport.Conditional && stale.Warning?.Id == 4317 && stale.Book?.Verified == false, "304 cannot revive expired price book");
        clock.Now = clock.Now.AddDays(-1);
        var direct = new Transport(json);
        using var other = new RegionalPricing(direct, clock);
        check((await other.Get("eastus", PricingSource.AzureRetail, default)).Book?.Verified == true && direct.Cards == 0, "direct-only mode never contacts StorageCosts");
        foreach (var id in new[] { "../x", "eastus?token=x", "eastus\n", "EastUS" })
        {
            try { await other.Get(id, source, default); throw new Exception("invalid region accepted"); }
            catch (InvalidDataException) { check(direct.Cards == 0, "invalid region rejected before request"); }
        }
        async Task<RegionalQuote> Read(Transport fake)
        {
            using var test = new RegionalPricing(fake, clock);
            return await test.Get("eastus", source, default);
        }
        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.NotFound, HttpStatusCode.MovedPermanently, HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable })
        {
            var result = await Read(new(json) { Status = status });
            check(result is { Book.Verified: false, Warning.Id: 4317 } && result.Book.Source == PricingSource.AzureRetail && !result.Book.Usable(options, clock.Now), "preview only on HTTP " + (int)status);
        }
        foreach (var bad in new[]{json.Replace("eastus","westus"),json.Replace("USD","EUR"),json.Replace("128","64"),
            json.Replace("2026-09-01","2026-09-03"),json.Replace("2026-09-02","2026-09-03"),
            json.Replace("2026-09-02","2026-09-01"),json.Replace("0.0002","0"),json.Replace("0.0002","-1"),
            json.Replace("0.0002","\"0.0002\""),json.Replace("standard","missing"),json.Replace("flexible\"","premium\""),
            json.Replace("false","true"),json.Replace("azure-retail-prices","other"),json.Replace("schemaVersion\": 1","schemaVersion\": 2"),
            json.Replace("10:00:00Z","10:00:00"), json.Replace("0.0002","0.1234567891234"),
            json.Replace("0.0002","1e500"),"{",new string('a',16385)})
            check((await Read(new(json) { Body = bad })).Warning?.Id == 4317, "invalid or incomplete rate card rejected");
        check((await Read(new(json) { Mime = "text/html" })).Warning?.Id == 4317, "unexpected content type rejected");
        check((await Read(new(json) { FailAzure = true })).Book?.Verified == false, "Azure unavailable holds price decisions");
        check((await Read(new(json) { Missing = true })).Warning?.Id == 4318, "missing Azure meter prevents verification");
        var mismatch = await Read(new(json) { Disagree = true });
        check(mismatch is { Warning.Id: 4318, Book.Verified: false } && mismatch.Book.Hourly(new(Tier.Standard, 1, 16)) == .2048m, "mismatch never blends providers");
        check((await Read(new(json) { FailAzure = true, Status = HttpStatusCode.NotFound })).Book == null, "both sources unavailable yields unknown");
        options.Placement = Mode.Automatic;
        check(Admission.PlacementReady(options, 2, 2, [mismatch.Warning!]), "price failures do not prevent profile checks");
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        try { await client.Get("eastus", source, cancel.Token); throw new Exception("Cancellation swallowed"); }
        catch (OperationCanceledException) { check(true, "cancellation propagates"); }
    }
}
