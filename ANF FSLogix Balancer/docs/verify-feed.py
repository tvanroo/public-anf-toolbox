#!/usr/bin/env python3
"""StorageCosts ANF v1 release check. Python 3.9+, standard library only."""
import argparse
import datetime as dt
import json
import pathlib
import re
import sys
import urllib.error
import urllib.parse
import urllib.request
from decimal import Decimal

UTC = dt.timezone.utc
LIMIT = 16384
METERS = {
    "standard": "Standard Capacity", "premium": "Premium Capacity",
    "ultra": "Ultra Capacity", "flexible": "Flexible Service Level Capacity",
    "extra": "Flexible Service Level Throughput MiBps",
}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def unique(pairs):
    result = {}
    for name, val in pairs:
        require(name not in result, "Duplicate JSON property")
        result[name] = val
    return result


def number(raw):
    require(re.fullmatch(r"[0-9]{1,4}(\.[0-9]{1,12})?", raw), "Use ordinary decimals with 1–12 fractional digits")
    return Decimal(raw)


def timestamp(value):
    require(re.fullmatch(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,7})?Z", value), "Use UTC Z timestamps")
    return dt.datetime.fromisoformat(value[:-1] + "+00:00")


def parse_card(body, region, now):
    require(len(body) <= LIMIT, "Rate card exceeds 16 KiB")
    card = json.loads(body.decode("utf-8"), object_pairs_hook=unique, parse_float=number,
                      parse_constant=lambda value: number(value))
    fixed = {"schemaVersion": 1, "currency": "USD", "source": "azure-retail-prices",
             "armRegionName": region, "flexibleIncludedMiBs": 128}
    fields = {"observedAt", "expiresAt", "coverage", "capacityUsdPerGiBHour", "flexibleExtraUsdPerMiBsHour"}
    require(isinstance(card, dict) and set(card) == set(fixed) | fields, "Unexpected v1 fields")
    for name, value in fixed.items():
        require(type(card[name]) is type(value) and card[name] == value, "Invalid " + name)
    coverage = card["coverage"]
    require(set(coverage) == {"coolAccess", "doubleEncryption", "negotiatedDiscounts"}
            and all(value is False for value in coverage.values()), "Incorrect coverage")
    start, end = timestamp(card["observedAt"]), timestamp(card["expiresAt"])
    require(start <= now < end <= start + dt.timedelta(days=1), "Future, stale or excessive validity interval")
    require(isinstance(card["capacityUsdPerGiBHour"], dict) and isinstance(coverage, dict), "Expected JSON objects")
    rates = dict(card["capacityUsdPerGiBHour"])
    require(set(rates) == set(METERS) - {"extra"}, "Expected four capacity tiers")
    rates["extra"] = card["flexibleExtraUsdPerMiBsHour"]
    for name, rate in rates.items():
        require(type(rate) in (int, Decimal) and 0 < rate <= 1000, "Invalid rate for " + name)
    return rates


class NoRedirects(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


client = urllib.request.build_opener(NoRedirects(), urllib.request.ProxyHandler({}))
client.addheaders = [("User-Agent", "StorageCosts-ANF-Release-Check/1.0")]


def get(url, etag=None):
    headers = {"Accept": "application/json"}
    if etag:
        headers["If-None-Match"] = etag
    try:
        with client.open(urllib.request.Request(url, headers=headers), timeout=10) as response:
            require(response.status == 200, "Unexpected HTTP response")
            require(response.headers.get_content_type() == "application/json", "Expected application/json")
            require("Set-Cookie" not in response.headers, "Unexpected cookie")
            return response.headers, response.read(LIMIT + 1)
    except urllib.error.HTTPError as error:
        if etag and error.code == 304:
            require(error.headers.get("ETag", etag) == etag, "ETag changed on 304")
            return error.headers, None
        raise


def azure_rates(region):
    query = "serviceName eq 'Azure NetApp Files' and armRegionName eq '" + region + "' and priceType eq 'Consumption'"
    url = "https://prices.azure.com/api/retail/prices?$filter=" + urllib.parse.quote(query)
    prices = {name: set() for name in METERS}
    for _ in range(10):
        require(url.startswith("https://prices.azure.com/"), "Unexpected retail pagination host")
        with client.open(url, timeout=15) as response:
            data = json.loads(response.read(2097152), parse_float=Decimal)
        for row in data["Items"]:
            if (row.get("armRegionName"), row.get("productName"), row.get("currencyCode"), row.get("type")) != (
                    region, "Azure NetApp Files", "USD", "Consumption"):
                continue
            for name, meter in METERS.items():
                unit = "1/Hour" if name == "extra" else "1 GiB/Hour"
                if row.get("meterName") == meter and row.get("unitOfMeasure") == unit and row["retailPrice"] > 0:
                    prices[name].add(row["retailPrice"])
        url = data.get("NextPageLink")
        if not url:
            break
    require(not url and all(len(p) == 1 for p in prices.values()), "Missing or ambiguous Azure meter")
    return {name: next(iter(values)) for name, values in prices.items()}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--fixture", action="store_true", help="Use the synthetic fixture and its fixed clock")
    mode.add_argument("--live", metavar="REGION", help="Check production and Azure Retail Prices anonymously")
    mode.add_argument("--file", type=pathlib.Path, help="Validate a local response with the current UTC time")
    parser.add_argument("--region", default="eastus", help="Expected ARM region for --file")
    args = parser.parse_args()
    region = args.live or ("eastus" if args.fixture else args.region)
    require(re.fullmatch("[a-z0-9]{1,64}", region), "Invalid ARM region")
    if args.live:
        url = "https://storagecosts.cloud/api/v1/rates/anf/" + region + ".json"
        headers, body = get(url)
        rates = parse_card(body, region, dt.datetime.now(UTC))
        tag = headers.get("ETag")
        require(tag and "public" in headers.get("Cache-Control", "").lower(), "Missing public caching or ETag")
        require(get(url, tag)[1] is None, "Expected 304 on immediate conditional GET")
        expected = azure_rates(region)
        for name, rate in rates.items():
            require(rate == expected[name], "Azure mismatch for " + name)
    else:
        file = pathlib.Path(__file__).with_name("eastus.example.json") if args.fixture else args.file
        clock = timestamp("2026-09-01T12:00:00Z") if args.fixture else dt.datetime.now(UTC)
        rates = parse_card(file.read_bytes(), region, clock)
    premium = 2048 * rates["premium"]
    flexible = 2048 * rates["flexible"] + 128 * rates["extra"]
    if args.fixture:
        require((premium, flexible) == (Decimal("0.8192"), Decimal("0.6912")), "Fixture totals changed")
    print(f"PASS {region} | 2 TiB Premium {premium} USD/h | 2 TiB Flexible at 256 MiB/s {flexible} USD/h")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, KeyError, TypeError, AttributeError, ArithmeticError) as error:
        sys.exit("FAIL " + str(error))
