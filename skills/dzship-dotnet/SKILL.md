---
name: dzship-dotnet
description: Build Algerian delivery and cash-on-delivery features in C# / .NET / ASP.NET Core with the dzship .NET client (Dzship.cs) and the dzship MCP server. Use whenever a .NET project creates, tracks, prices, labels or cancels parcels with Algerian couriers (Yalidine, ZR Express, Maystro, NOEST, Ecotrack couriers and others), needs wilaya, commune or stop-desk data for an address form, or mentions dzship, livraison or COD in Algeria, even if the user names only a courier and not dzship.
---

# dzship for .NET

dzship is one free HTTP API for Algerian couriers: no signup and no API key. The merchant's own courier credentials go with each call. There are two ways to reach it, for two different jobs:

- **MCP server** (`https://freeship.dzbuild.com/mcp`): for you, while you work. Look up courier keys and credential fields, check commune spellings, try a sandbox parcel, track a real one.
- **.NET client** (`Dzship.cs`): for the application you are writing.

Application code calls the client, never the MCP server.

## Before touching real parcels

The courier `sandbox` needs no credentials and creates nothing. Develop and test with it.

- Ask the user before creating or cancelling a parcel with any other courier, whether through MCP or by running code. It acts on their account and can cost money.
- Keep courier credentials out of the conversation, source files and commits. In .NET use user secrets or environment variables. For MCP, send them as a connection header (below), not as a tool argument.
- Call dzship from server code only. Credentials in a browser or mobile app can be read by anyone.

## Connect the MCP server

```bash
claude mcp add --transport http dzship https://freeship.dzbuild.com/mcp
```

Other clients: add the same URL as a Streamable HTTP server. To let MCP calls use real credentials, set the header `X-Courier-Credentials` to a JSON object keyed by courier key, such as `{"yalidine":{"apiId":"…","apiToken":"…"}}`. Guide: https://freeship.dzbuild.com/docs/mcp

| Tool | Use it for |
|---|---|
| `list_couriers` (`q`, `platform`) | The courier key, its credential field names, what it supports |
| `list_wilayas` (`code`, `q`, `all`) | Wilaya codes and names |
| `list_communes` (`wilaya`, `q`) | Exact commune spellings; pass at least one argument |
| `create_parcel`, `track_parcel`, `get_rates`, `list_stop_desks`, `cancel_parcel` | The same calls as the API |

There is no label tool. Use `LabelAsync` in code.

Without MCP, the same data is at `GET https://freeship.dzbuild.com/v1/couriers`, `/v1/wilayas` and `/v1/communes`.

## Add the client

It is one file with no NuGet package, tested on .NET 10 and .NET 11. Copy it into the project; do not write HTTP calls by hand or look for a NuGet package.

```bash
curl -fsSL -o Dzship.cs https://raw.githubusercontent.com/DZBuild-com/dzship/main/clients/dotnet/Dzship.cs
```

If that returns 404, take `clients/dotnet/Dzship.cs` from a checkout of the repository. Do not edit the copy, so it can be updated by replacing it. It is not safe to trim or compile with Native AOT, and it does not support .NET Framework.

## API

Namespace `Dzship`. Every method is async and takes an optional `CancellationToken`.

```csharp
new DzshipClient(courier, credentials?, options?, httpClient?, gateway?, timeout?)
    CreateOrderAsync(DzshipOrder)        // TrackingNumber, CourierReference?, LabelUrl?, Status, Reference
    TrackAsync(trackingNumber)           // Status, Events[Status, RawStatus, Timestamp]
    RatesAsync(DzshipRatesQuery)         // DeliveryFee, ReturnFee?, CodFee?, Total, Currency
    DesksAsync(wilayaCode)               // Id, Name, WilayaCode, CommuneName?, Address?
    LabelAsync(trackingNumber)           // Format ("pdf", "zpl", "url"), Data, Url?, GetBytes()
    CancelAsync(trackingNumber)          // Cancelled

new DzshipReference(httpClient?, gateway?, timeout?)
    GetCouriersAsync(search?, platform?) // Key, Name, RequiredCredentials, Capabilities
    GetWilayasAsync(search?, all)        // Code, NameFr, NameAr, CourierSupported, ShipAs?
    GetWilayaAsync(code)
    GetCommunesAsync(wilaya?, search?)   // WilayaCode, NameFr, NameAr, ShipAs?
```

`DzshipOrder` requires `Recipient` (`FullName`, `Phone`, `WilayaCode`, `CommuneName`; optional `PhoneAlt`, and `AddressLine`, which you should send for home delivery), `DeliveryType` (`"home"` or `"stopdesk"`), `ProductList` and `CodAmount`. Optional: `Reference`, `StopDeskId`, `WeightKg`, `DeclaredValue`, `FreeShipping`, `IsExchange`, `HasOpenPackage`, `Notes`.

`DzshipRatesQuery` requires `ToWilaya` and `DeliveryType`. Optional: `FromWilaya`, `ToCommune`, `Tier` (`"express"` or `"economic"`), `CodAmount`.

`DzshipOptions`: `FromWilaya` (the Yalidine family needs it), `BaseUrl` (only the generic `ecotrack` courier), `TimeoutMs`.

```csharp
using Dzship;

var client = new DzshipClient("sandbox");

var parcel = await client.CreateOrderAsync(new DzshipOrder
{
    Reference = "ORD-1042",
    Recipient = new DzshipRecipient
    {
        FullName = "Amine Bouzid", Phone = "0551234567",
        WilayaCode = 16, CommuneName = "Bab Ezzouar", AddressLine = "Bt 4",
    },
    DeliveryType = "home", ProductList = "Sneakers x1", CodAmount = 4500,
}); // no request token on a create: see below

var tracking = await client.TrackAsync(parcel.TrackingNumber, cancellationToken);
```

Going to a real courier changes the constructor only:

```csharp
var client = new DzshipClient("yalidine",
    new Dictionary<string, string>
    {
        ["apiId"] = configuration["Yalidine:ApiId"]!,
        ["apiToken"] = configuration["Yalidine:ApiToken"]!,
    },
    new DzshipOptions { FromWilaya = 16 });
```

Take the courier key and the field names from `list_couriers`. Do not guess them.

## ASP.NET Core

Register a named `HttpClient` with no resilience handler and pass it in:

```csharp
builder.Services.AddHttpClient("dzship");
builder.Services.AddScoped(sp => new DzshipClient(
    "sandbox",
    httpClient: sp.GetRequiredService<IHttpClientFactory>().CreateClient("dzship")));
```

A standard resilience handler retries POST, so one order can ship twice, and it gives up on each attempt after 10 seconds. If the app adds one to every client (`ConfigureHttpClientDefaults`, Aspire service defaults), remove it here:

```csharp
#pragma warning disable EXTEXP0001
builder.Services.AddHttpClient("dzship").RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
```

## A failed create may still have created the parcel

This is the mistake that costs money, so handle it wherever you write a create call. No API call finds a parcel by your reference.

```csharp
try
{
    parcel = await client.CreateOrderAsync(order);
}
catch (DzshipException e) when (e.Status == 0 || e.Status >= 500
    || e.Code is "HTTP_ERROR" or "invalid_response")
{
    // Unknown outcome: mark the order for a manual check on the courier's dashboard.
    // Do not retry, and do not mark it as failed.
}
catch (DzshipException e)
{
    // Refused: show e.Message (and e.Fields) to the merchant and let them fix it.
}
```

A cancellation of your own token stays an `OperationCanceledException`, and after the request has left, its outcome is unknown too. In a web app, do not pass the request's cancellation token to `CreateOrderAsync`, so a closed browser tab cannot abandon a create halfway.

Save the order as "sending" before the call and store the tracking number after it, so a crash leaves a trace. The server's error text can repeat customer data: think before logging it.

| `Code` | Meaning |
|---|---|
| `VALIDATION_ERROR`, `invalid_phone` | Fix the input |
| `CONFIGURATION_ERROR` | Unknown courier or missing credential |
| `NOT_SUPPORTED` | This courier has no such operation |
| `COURIER_ERROR` | The courier refused; the message says why |
| `rate_limited` | Wait `e.RetryAfter`, then send again |
| `overloaded` | Lookups and tracking: retry shortly. A create: unknown outcome, as above |
| `timeout`, `network_error`, `invalid_response`, `HTTP_ERROR` | No readable answer |

## Facts that get parcels rejected

- **Never write wilaya or commune lists from memory.** Get them from the API and cache them for a day.
- **Wilayas 59 to 69** exist in law, but couriers do not accept them. Send the `ShipAs` code from `GetWilayasAsync(all: true)`.
- **Communes** are spelled as `GetCommunesAsync` returns them. Some names repeat, so match within the chosen wilaya.
- **Phones** are Algerian mobiles (`05`, `06`, `07`).
- **`CodAmount`** is whole dinars including the delivery fee the customer pays, and `0` for prepaid.
- **Stop desk:** `DeliveryType = "stopdesk"`, `StopDeskId` = the desk's `Id`, and `CommuneName` = the desk's `CommuneName` when it has one.
- **Labels:** `GetBytes()` returns the file for `pdf` and `zpl`, and null for `url`; open `Url` then, and do not store it, as some links expire. Terminal Delivery takes `CourierReference` instead of the tracking number.
- **Support varies:** check `Capabilities` (`label`, `cancelShipment`, `listStopDesks`) before offering a button. A cancel only works before the courier collects the parcel.
- **Statuses** are strings: `created`, `pending_pickup`, `picked_up`, `in_transit`, `at_hub`, `out_for_delivery`, `delivery_attempted`, `delivered`, `on_hold`, `return_in_transit`, `returned`, `cancelled`, `lost`, `unknown`. Keep a default branch and show `RawStatus` for `unknown`.
- **Limits per IP:** 200 creates an hour, 1,000 a day and 10 a day per recipient phone; tracking 60 a minute and 5,000 a day. Poll in the background with a delay, not on every page view.

Full reference: https://freeship.dzbuild.com/llms.txt
