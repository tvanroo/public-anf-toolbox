using System.Net;
using System.Text.Json.Nodes;
using System.Net.Http.Json;
namespace Balancer;

sealed class FakeArm : HttpMessageHandler
{
    readonly Dictionary<string, JsonNode> objects = new(StringComparer.OrdinalIgnoreCase);
    public bool Intent;
    public bool LoseResponse;
    int writes;
    string[] patchFields = [];
    static HttpResponseMessage Ok(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        var path = uri.AbsolutePath;
        if (uri.Host == "169.254.169.254") return Ok(new { access_token = "synthetic" });
        if (uri.Host != "management.azure.com" || request.Headers.Authorization?.Parameter != "synthetic") throw new InvalidDataException();
        if (request.Method == HttpMethod.Get)
        {
            if (objects.TryGetValue(path, out var item)) return Ok(item);
            if (path.EndsWith("/diagnosticSettings")) return Ok(new { value = Array.Empty<object>() });
            if (path.EndsWith("/volumes") || path.EndsWith("/capacityPools"))
                return Ok(new { value = objects.Where(pair => pair.Key[..pair.Key.LastIndexOf('/')] == path).Select(pair => pair.Value).ToArray() });
            return new(HttpStatusCode.NotFound);
        }
        if (!Intent) throw new Exception("Mutation issued before journal");
        writes++;
        var body = request.Content == null ? null : await request.Content.ReadFromJsonAsync<JsonNode>(ct);
        if (request.Method == HttpMethod.Patch)
        {
            patchFields = body!["properties"]!.AsObject().Select(pair => pair.Key).ToArray();
            var props = objects[path]["properties"]!;
            foreach (var pair in body!["properties"]!.AsObject()) props[pair.Key] = pair.Value?.DeepClone();
            if (props["customThroughputMibps"] != null) props["totalThroughputMibps"] = props["customThroughputMibps"]!.DeepClone();
        }
        else if (request.Method == HttpMethod.Put)
        {
            if (request.Headers.IfNoneMatch.Count != 1 || objects.ContainsKey(path)) throw new InvalidOperationException();
            var props = body!["properties"]!;
            props["poolId"] = Guid.NewGuid().ToString();
            props["provisioningState"] = "Succeeded";
            props["totalThroughputMibps"] = 128;
            props["utilizedThroughputMibps"] = 0;
            body["id"] = path;
            objects.Add(path, body);
        }
        else if (request.Method == HttpMethod.Post && path.EndsWith("/poolChange"))
        {
            var original = path[..path.LastIndexOf('/')];
            var target = body!["newPoolResourceId"]!.ToString() + "/volumes/" + original.Split('/').Last();
            var moved = objects[original];
            objects.Remove(original); moved["id"] = target; objects.Add(target, moved);
        }
        else if (request.Method == HttpMethod.Delete) objects.Remove(path);
        else throw new InvalidOperationException();
        if (LoseResponse) { LoseResponse = false; throw new HttpRequestException("Synthetic reply lost"); }
        return Ok(new { });
    }
    public static async Task Exercise(string pool, string id, Action<bool, string> check)
    {
        var fake = new FakeArm();
        using var azure = new Azure(fake);
        var o = new Options { Pools = [pool], Paths = [id + @" | \\srv\profiles"], MaxPoolCount = 3, MaxTotalTiB = 12, MaxFlexibleMiBs = 1024, MaximumPoolTiB = 8, MaximumPoolMiBs = 1000 };
        string uuid = Guid.NewGuid().ToString();
        string volume = Guid.NewGuid().ToString();
        var root = fake.objects[pool] = System.Text.Json.JsonSerializer.SerializeToNode(new
        {
            id = pool,
            location = "westus2",
            properties = new
            {
                poolId = uuid,
                qosType = "Manual",
                serviceLevel = "Premium",
                size = 2L << 40,
                totalThroughputMibps = 128,
                utilizedThroughputMibps = 30,
                provisioningState = "Succeeded"
            }
        })!;
        var disk = fake.objects[id] = System.Text.Json.JsonSerializer.SerializeToNode(new
        {
            id,
            properties = new
            {
                fileSystemId = volume,
                usageThreshold = 100L << 30,
                throughputMibps = 30,
                networkFeatures = "Standard",
                provisioningState = "Succeeded"
            }
        })!;
        Capacity Current() => Azure.Describe(pool, root, [disk], o, null);
        var baseline = Current();
        var quota = new ActionPlan(Change.Quota, pool, id, volume, baseline.Stamp, 150);
        async Task Submit(ActionPlan op, params Capacity[] world)
        {
            fake.Intent = false;
            await azure.Apply(o, world, op, () => fake.Intent = true, default);
        }
        Task<string?> Read(ActionPlan op) => azure.Confirm(op, o, default);
        fake.LoseResponse = true;
        try { await Submit(quota, baseline); } catch (HttpRequestException) { }
        check(await Read(quota) == volume && fake.writes == 1 && Current().Disks.Single().MiBs == 30, "ARM loss after quota commit requires readback only");
        try { await Submit(quota, baseline); } catch (InvalidOperationException) { }
        check(!fake.Intent && fake.writes == 1, "fresh read rejects stale quota intent");
        var rate = quota with { Kind = Change.Rate, Value = 60, Prior = Current().Stamp };
        await Submit(rate, Current());
        check(await Read(rate) == volume && Current().Disks.Single().GiB == 150, "rate PATCH preserves size");
        root["properties"]!["utilizedThroughputMibps"] = 60;
        var create = new ActionPlan(Change.Create, pool, pool + "-new", uuid, Current().Stamp, Target: new(Tier.Ultra, 1, 128), Owner: "controller");
        await Submit(create, Current());
        var created = await Read(create);
        check(Guid.TryParse(created, out _), "ARM create once and recover provider UUID");
        var dest = Azure.Describe(create.Id, fake.objects[create.Id], [], o, null);
        var remove = new ActionPlan(Change.Retire, create.Id, create.Id, created!, dest.Stamp, Owner: "other");
        try { await Submit(remove, Current(), dest); } catch (InvalidOperationException) { }
        check(!fake.Intent && fake.writes == 3, "refuse foreign pool deletion");
        var transfer = new ActionPlan(Change.Transfer, pool, id, volume, Current().Stamp, Destination: dest.Id, DestinationUuid: created, DestinationStamp: dest.Stamp);
        fake.objects[create.Id]["properties"]!["serviceLevel"] = "Flexible";
        var blocked = Azure.Describe(create.Id, fake.objects[create.Id], [], o, null);
        try { await Submit(transfer with { DestinationStamp = blocked.Stamp }, Current(), blocked); } catch (InvalidOperationException) { }
        check(!fake.Intent && fake.writes == 3, "ARM rejects flexible destination before persisting intent");
        fake.objects[create.Id]["properties"]!["serviceLevel"] = "Ultra";
        root["properties"]!["serviceLevel"] = "Flexible";
        try { await Submit(transfer with { Prior = Current().Stamp }, Current(), dest); } catch (InvalidOperationException) { }
        check(!fake.Intent && fake.writes == 3, "ARM rejects flexible source");
        root["properties"]!["serviceLevel"] = "Premium";
        await Submit(transfer, Current(), dest);
        check(await Read(transfer) == volume && !fake.objects.ContainsKey(id), "poolChange validates UUID and old path disappearance");
        root["properties"]!["utilizedThroughputMibps"] = 0;
        root["properties"]!["serviceLevel"] = "Flexible";
        var flex = Azure.Describe(pool, root, [], o, null);
        var resize = new ActionPlan(Change.Pool, pool, pool, uuid, flex.Stamp, Target: new(Tier.Flexible, 3, 256));
        await Submit(resize, flex);
        check(await Read(resize) == uuid, "Flexible PATCH sends size and custom throughput");
        flex = Azure.Describe(pool, root, [], o, null);
        var rateOnly = resize with { Prior = flex.Stamp, Target = new(Tier.Flexible, 3, 280) };
        await Submit(rateOnly, flex);
        check(await Read(rateOnly) == uuid && fake.patchFields.SequenceEqual(["customThroughputMibps"]), "Flexible rate-only write omits capacity");
        flex = Azure.Describe(pool, root, [], o, null);
        var sizeOnly = resize with { Prior = flex.Stamp, Target = new(Tier.Flexible, 4, 280) };
        await Submit(sizeOnly, flex);
        check(await Read(sizeOnly) == uuid && fake.patchFields.SequenceEqual(["size"]), "Flexible size-only write omits throughput");
        o.RetirementApprovals = [uuid];
        var empty = Azure.Describe(pool, root, [], o, null);
        var retire = new ActionPlan(Change.Retire, pool, pool, uuid, empty.Stamp);
        await Submit(retire, empty);
        check(await Read(retire) == uuid && fake.writes == 8, "approved empty pool disappears from inventory");
        check(Azure.SnapshotPath(@"\\server\share\profiles", "snap").Replace('/', '\\') == @"\\server\share\~snapshot\snap\profiles", "snapshot preparation keeps relative path");
    }
}
