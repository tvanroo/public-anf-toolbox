# StorageCosts API developer handoff

## Deliver a public ANF rate card

Add **GET /api/v1/rates/anf/{armRegionName}.json** on **storagecosts.cloud**. Start with [East US](https://storagecosts.cloud/api/v1/rates/anf/eastus.json), then enable every supported commercial Azure region with all five prices. The Windows controller already uses this exact address. The initial anonymous probe received HTTP 401. Rollout is complete when the live checks below pass.

The balancer calculates cost and ranks approved pool configurations locally. StorageCosts only supplies public list rates. Check both edge rules and the API handler. The release checker identifies itself as `StorageCosts-ANF-Release-Check/1.0`. The controller can omit User-Agent. Neither should see a browser challenge. Keep the existing [partner calculators](https://storagecosts.cloud/llms-full.txt), guidance, options, capabilities and account controls under their current access policies.

### Routing and data flow

1. In SCdC, register a narrow public GET handler before the partner bearer check in the routing path for `server/partner-api.mjs`. Match the exact path, restrict the region to lowercase ASCII letters and digits, 1–64 characters, and look it up in the supported region list. Reject aliases, unexpected query parameters, encoded path separators and traversal. Avoid a public wildcard on the partner API.
2. Use the regional price worker’s saved public data. Publish complete documents atomically. Requests must be cache reads and must never run a calculator, make upstream pricing calls or refresh the worker. No API key, cookie, tenant, user, resource ID, capacity, volume or throughput input is required.
3. Select the [Azure Retail Prices API](https://learn.microsoft.com/en-us/rest/api/cost-management/retail-prices/azure-retail-prices) rows with exact region, product and service **Azure NetApp Files**, currency **USD**, and type **Consumption**. Preserve hourly rates as received. Never substitute a negotiated, reservation, double-encrypted, cool-access, backup or replication price. Missing, zero or conflicting prices make a card unavailable.
4. Document the public operation in OpenAPI with a route-level empty security array. Keep global partner authentication intact. Add the route to the public API guide and monitor response codes and observation age by region.

## Wire format

Use [the v1 JSON Schema](anf-rates-v1.schema.json) and [the shared test card](eastus.example.json). The example contains **synthetic rates and a fixed historical clock**. Never serve it in production. The controller rejects unknown, duplicate or missing fields. Introduce incompatible changes in a new route version.

| JSON field | Exact Azure meter | Unit from Azure |
| --- | --- | --- |
| capacityUsdPerGiBHour.standard | Standard Capacity | 1 GiB/Hour |
| capacityUsdPerGiBHour.premium | Premium Capacity | 1 GiB/Hour |
| capacityUsdPerGiBHour.ultra | Ultra Capacity | 1 GiB/Hour |
| capacityUsdPerGiBHour.flexible | Flexible Service Level Capacity | 1 GiB/Hour |
| flexibleExtraUsdPerMiBsHour | Flexible Service Level Throughput MiBps | 1/Hour |

- Send UTF-8 JSON without a BOM, at most 16,384 bytes. Use JSON numbers greater than zero and at most 1,000 with up to 12 decimal places. No quoted numbers, exponent notation or rounding to display precision. For example, serialize a small rate as `0.000082`.
- Use integer `schemaVersion` 1 and integer `flexibleIncludedMiBs` 128. The source literal is `azure-retail-prices`. Echo the exact requested `armRegionName`. Set all three coverage flags to false.
- UTC timestamps must end in Z with seconds and optional 1–7 fractional digits. Set `observedAt` to the oldest successful upstream observation across the five prices. Set `expiresAt` no later than the earliest upstream expiry or 24 hours after that observation, whichever comes first. The observation must be current at delivery. Never renew it on a cache hit or reserialization.
- The controller charges capacity in GiB per hour. For Flexible, add the extra rate times the positive difference between allocated pool MiB/s and 128, once per pool. A synthetic 2 TiB Premium pool costs **0.8192 USD/h**. A synthetic 2 TiB Flexible pool at 256 MiB/s costs **0.6912 USD/h**. The controller compares Flexible allocations in place and only considers transfers among Standard, Premium and Ultra.

## HTTP behavior

| Request or state | Expected response |
| --- | --- |
| Supported, fresh region | 200 application/json, ETag and public Cache-Control. Use a maximum age of the smaller of 900 seconds and remaining validity. No redirects or Set-Cookie. |
| Matching If-None-Match and still fresh | 304 with no body, same ETag and remaining freshness. Hash the full representation including both timestamps. |
| Invalid input, unknown region or unsupported method | 400 for malformed requests, 404 for unsupported regions, 405 for other methods. Preserve existing access controls elsewhere. |
| Supported region with stale, incomplete or conflicting upstream data | 503 with Retry-After and no-store. Never send an expired 304, empty success or partial card. |
| Rate limit reached | 429 with Retry-After. Apply rate limits at the edge. |

## Acceptance and rollout

Run the included [Python checker](verify-feed.py) with Python 3.9 or newer. It uses only the standard library. The fixture check is offline. The file check uses the real clock and accepts a saved staging response. The live check uses anonymous HTTPS, verifies ETag revalidation and compares all five rates with Azure.

```sh
python3 verify-feed.py --fixture
python3 verify-feed.py --file staging-response.json --region eastus
python3 verify-feed.py --live eastus
```

Before release, test unknown regions, missing meters, expired data, a changed rate with a new ETag and failed worker refreshes. Confirm anonymous calculator calls still require authentication. Run the live check in East US and a second supported region. Return the deployment revision, region, HTTP status, observation time, ETag and verification output to the balancer developer. No credentials or customer data are needed.

For a coordinated rollback, disable only the rate route. The controller preserves estimation from Azure when possible and suspends unverified automated economic actions. Operators may choose AzureRetail explicitly. The rate card never provides commands or policy.
