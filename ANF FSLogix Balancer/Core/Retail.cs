using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
namespace Balancer;

public sealed record PriceBook(string Region, DateTimeOffset Checked, Dictionary<string, decimal> Meters)
{
    public PricingSource Source { get; init; } = PricingSource.AzureRetail;
    public DateTimeOffset Expires { get; init; } = Checked.AddHours(24);
    public bool Verified { get; init; } = true;
    public bool Current(DateTimeOffset now) => Checked <= now && now - Checked < TimeSpan.FromHours(24) && now < Expires;
    public bool Usable(Options o, DateTimeOffset now) => o.PublicRetailPreview && Verified && Source == o.Pricing && Current(now);

    public static PriceBook From(string region, DateTimeOffset now, IEnumerable<JsonNode> rows)
    {
        var values = new Dictionary<string, decimal>();
        foreach (var row in rows)
        {
            if (row["armRegionName"]?.ToString() != region || row["currencyCode"]?.ToString() != "USD" ||
               row["type"]?.ToString() != "Consumption" || row["productName"]?.ToString() != "Azure NetApp Files") continue;
            var meter = row["meterName"]?.ToString() ?? "";
            var unit = meter == "Flexible Service Level Throughput MiBps" ? "1/Hour" : "1 GiB/Hour";
            if (row["unitOfMeasure"]?.ToString() != unit || !decimal.TryParse(row["retailPrice"]?.ToString(),
                NumberStyles.Float, CultureInfo.InvariantCulture, out var price) || price <= 0) continue;
            if (!values.TryAdd(meter, price) && values[meter] != price) values[meter] = 0;
        }
        return new(region, now, values);
    }
    public decimal? Hourly(PoolTarget target)
    {
        bool flex = target.Tier == Tier.Flexible;
        var name = flex ? "Flexible Service Level Capacity" : target.Tier + " Capacity";
        var gib = Meters.GetValueOrDefault(name);
        var throughput = Meters.GetValueOrDefault("Flexible Service Level Throughput MiBps");
        var paid = flex ? Math.Max(0, target.MiBs - 128) : 0;
        if (gib <= 0 || paid > 0 && throughput <= 0) return null;
        return target.TiB * 1024m * gib + paid * throughput;
    }
}

internal sealed class Retail(TimeProvider clock)
{
    readonly Dictionary<string, PriceBook> cache = new();
    public async Task<PriceBook> Fetch(HttpClient http, string region, CancellationToken ct)
    {
        if (!Regex.IsMatch(region, "^[a-z0-9]+$")) throw new InvalidDataException();
        if (cache.TryGetValue(region, out var book) && book.Current(clock.GetUtcNow())) return book;
        var filter = $"serviceName eq 'Azure NetApp Files' and armRegionName eq '{region}' and priceType eq 'Consumption'";
        string next = "https://prices.azure.com/api/retail/prices?$filter=" + Uri.EscapeDataString(filter);
        List<JsonNode> rows = [];
        var seen = new HashSet<string>();
        while (!string.IsNullOrEmpty(next))
        {
            if (!next.StartsWith("https://prices.azure.com/", StringComparison.OrdinalIgnoreCase) ||
                !seen.Add(next) || seen.Count > 10) throw new InvalidDataException();
            var page = JsonNode.Parse(await http.GetStringAsync(next, ct))!;
            rows.AddRange(page["Items"]!.AsArray().OfType<JsonNode>());
            next = page["NextPageLink"]?.ToString() ?? "";
        }
        return cache[region] = PriceBook.From(region, clock.GetUtcNow(), rows) with { Expires = clock.GetUtcNow().AddHours(1) };
    }
}
