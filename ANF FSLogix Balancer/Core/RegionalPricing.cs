using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Balancer;

public enum PricingSource { StorageCosts, AzureRetail }
public record RegionalQuote(PriceBook? Book, Issue? Warning)
{
    public string Label => Book switch
    {
        null => "No estimate",
        { Source: PricingSource.AzureRetail, Verified: false } => "Azure fallback | estimate only",
        { Verified: false } => "StorageCosts | estimate only",
        { Source: PricingSource.StorageCosts } => "StorageCosts | Azure verified",
        _ => "Azure retail"
    };
}

public static class RateCard
{
    public const int MaxBytes = 16384;
    public const string Extra = "Flexible Service Level Throughput MiBps";
    public static string CapacityMeter(string tier) => tier == "flexible" ? "Flexible Service Level Capacity" : char.ToUpperInvariant(tier[0]) + tier[1..] + " Capacity";
    static readonly string[] tiers = ["standard", "premium", "ultra", "flexible"];
    static void Require(bool ok) { if (!ok) throw new InvalidDataException("Invalid StorageCosts rate card"); }
    static void Shape(JsonElement value, params string[] names)
    {
        Require(value.ValueKind == JsonValueKind.Object);
        var remaining = new HashSet<string>(names, StringComparer.Ordinal);
        foreach (var p in value.EnumerateObject()) Require(remaining.Remove(p.Name));
        Require(remaining.Count == 0);
    }
    static decimal Rate(JsonElement field)
    {
        Require(Regex.IsMatch(field.GetRawText(), @"^(0|[1-9][0-9]{0,3})(\.[0-9]{1,12})?\z"));
        var n = field.GetDecimal();
        Require(n > 0 && n <= 1000m && decimal.Round(n, 12) == n);
        return n;
    }
    static DateTimeOffset Utc(JsonElement field)
    {
        var raw = field.GetString();
        Require(raw != null && raw.EndsWith('Z') && Regex.IsMatch(raw, @"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,7})?Z\z"));
        return field.GetDateTimeOffset();
    }
    public static PriceBook Parse(ReadOnlyMemory<byte> utf8, string region, DateTimeOffset now)
    {
        Require(utf8.Length <= MaxBytes);
        using var doc = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 4 });
        var root = doc.RootElement;
        Shape(root, "schemaVersion", "armRegionName", "currency", "source", "observedAt", "expiresAt", "capacityUsdPerGiBHour",
            "flexibleExtraUsdPerMiBsHour", "flexibleIncludedMiBs", "coverage");
        Require(root.GetProperty("schemaVersion").GetInt32() == 1 && root.GetProperty("armRegionName").GetString() == region &&
                root.GetProperty("currency").GetString() == "USD" && root.GetProperty("source").GetString() == "azure-retail-prices" &&
                root.GetProperty("flexibleIncludedMiBs").GetInt32() == 128);
        var observed = Utc(root.GetProperty("observedAt"));
        var expiry = Utc(root.GetProperty("expiresAt"));
        Require(observed <= now && expiry > now && expiry - observed <= TimeSpan.FromHours(24));
        var coverage = root.GetProperty("coverage");
        Shape(coverage, "coolAccess", "doubleEncryption", "negotiatedDiscounts");
        Require(coverage.EnumerateObject().All(p => p.Value.ValueKind == JsonValueKind.False));
        var rates = root.GetProperty("capacityUsdPerGiBHour");
        Shape(rates, tiers);
        var meters = tiers.ToDictionary(CapacityMeter, t => Rate(rates.GetProperty(t)));
        meters[Extra] = Rate(root.GetProperty("flexibleExtraUsdPerMiBsHour"));
        return new(region, observed, meters) { Source = PricingSource.StorageCosts, Expires = expiry, Verified = false };
    }
}

public sealed class RegionalPricing : IDisposable
{
    // This client is isolated from ARM, IMDS and the authenticated host endpoint.
    readonly HttpClient http;
    readonly TimeProvider clock;
    readonly Retail azure;
    record Cached(PriceBook Card, EntityTagHeaderValue? Tag, DateTimeOffset Refresh);
    readonly Dictionary<string, Cached> cached = new();
    readonly Dictionary<(string, PricingSource), (RegionalQuote Quote, DateTimeOffset Until)> recent = new();
    public RegionalPricing() : this(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, UseDefaultCredentials = false }, TimeProvider.System) { }
    internal RegionalPricing(HttpMessageHandler transport, TimeProvider time)
    {
        clock = time; azure = new(time);
        http = new(transport) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 2 * 1024 * 1024 };
    }
    public void Dispose() => http.Dispose();
    static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
    async Task<PriceBook> Feed(string region, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var old = cached.GetValueOrDefault(region);
        if (old != null && old.Card.Current(now) && now < old.Refresh) return old.Card;
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://storagecosts.cloud/api/v1/rates/anf/{region}.json");
        req.Headers.Accept.ParseAdd("application/json");
        if (old?.Tag != null && old.Card.Current(now)) req.Headers.IfNoneMatch.Add(old.Tag);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        now = clock.GetUtcNow();
        PriceBook card;
        if (res.StatusCode == HttpStatusCode.NotModified && old?.Tag != null && old.Card.Current(now) &&
           (res.Headers.ETag == null || res.Headers.ETag.Equals(old.Tag))) card = old.Card;
        else
        {
            if (res.StatusCode != HttpStatusCode.OK) throw new HttpRequestException("Feed unavailable", null, res.StatusCode);
            if (!string.Equals(res.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                res.Content.Headers.ContentLength > RateCard.MaxBytes) throw new InvalidDataException();
            await res.Content.LoadIntoBufferAsync(RateCard.MaxBytes, deadline.Token);
            card = RateCard.Parse(await res.Content.ReadAsByteArrayAsync(deadline.Token), region, clock.GetUtcNow());
        }
        var tag = res.StatusCode == HttpStatusCode.NotModified ? old!.Tag : res.Headers.ETag;
        var interval = res.Headers.CacheControl?.NoCache == true ? TimeSpan.Zero : res.Headers.CacheControl?.MaxAge ?? TimeSpan.FromMinutes(15);
        var refresh = now + (interval < TimeSpan.FromMinutes(15) ? interval : TimeSpan.FromMinutes(15));
        if (res.Headers.CacheControl?.NoStore == true) cached.Remove(region);
        else cached[region] = new(card, tag, Min(refresh, card.Expires));
        return card;
    }

    public async Task<RegionalQuote> Get(string region, PricingSource source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Regex.IsMatch(region, @"^[a-z0-9]{1,64}\z") || !Enum.IsDefined(source)) throw new InvalidDataException();
        var key = (region, source);
        var now = clock.GetUtcNow();
        if (recent.TryGetValue(key, out var last) && now < last.Until && last.Quote.Book?.Current(now) != false) return last.Quote;
        PriceBook? card = null, retail = null;
        string failure = "unavailable or invalid";
        if (source == PricingSource.StorageCosts)
        {
            try { card = await Feed(region, ct); }
            catch (HttpRequestException ex) when (!ct.IsCancellationRequested && ex.StatusCode != null) { failure = "HTTP " + (int)ex.StatusCode; }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException or InvalidOperationException or FormatException or IOException) { }
        }
        try { retail = await azure.Fetch(http, region, ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        now = clock.GetUtcNow();
        if (card?.Current(now) == false) card = null;
        if (retail?.Current(now) == false || retail?.Meters.Count == 0) retail = null;
        RegionalQuote result;
        if (source == PricingSource.AzureRetail) result = new(retail, null);
        else if (card == null)
            result = new(retail == null ? null : retail with { Verified = false }, new(4317, region, $"StorageCosts rate card {failure}. Automatic price decisions held."));
        else if (retail == null || card.Meters.Any(m => retail.Meters.GetValueOrDefault(m.Key) != m.Value))
            result = new(card, new(4318, region, "Azure retail verification failed or rates differ. Automatic price decisions held."));
        else result = new(card with { Verified = true, Expires = Min(card.Expires, retail.Expires) }, null);
        var until = now.AddMinutes(5);
        if (source == PricingSource.StorageCosts && card != null)
            until = cached.TryGetValue(region, out var entry) ? Min(until, entry.Refresh) : now;
        recent[key] = (result, until);
        return result;
    }
}
