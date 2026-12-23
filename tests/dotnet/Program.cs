// Offline checks of the .NET client, against a fake HttpMessageHandler:
//   dotnet run --project tests/dotnet -f net10.0
// Add "-- --live" to also run the smoke test against the real API with the sandbox courier.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Dzship;

const string Base = "https://freeship.dzbuild.com";
var failures = 0;
var total = 0;

async Task Test(string name, Func<Task> body)
{
    total++;
    try
    {
        await body().WaitAsync(TimeSpan.FromSeconds(60));
        Console.WriteLine($"ok    {name}");
    }
    catch (Exception e)
    {
        failures++;
        Console.WriteLine($"FAIL  {name}\n      {e.GetType().Name}: {e.Message}");
    }
}

// ---- requests ----

await Test("create sends the exact URL, headers and body", async () =>
{
    var fake = Fake.Ok("""{"trackingNumber":"T1","status":"created","reference":"R"}""");
    var client = new DzshipClient("yalidine",
        new Dictionary<string, string> { ["apiId"] = "id", ["apiToken"] = "tok" },
        new DzshipOptions { FromWilaya = 16 }, fake.Client);
    await client.CreateOrderAsync(Order());
    var call = fake.Calls.Single();
    Equal("POST", call.Method);
    Equal(Base + "/v1/orders", call.Url);
    Equal("application/json", call.ContentType);
    Equal("dzship-dotnet/1.0", call.UserAgent);
    Json("""
        {"courier":"yalidine","credentials":{"apiId":"id","apiToken":"tok"},"options":{"fromWilaya":16},
         "order":{"recipient":{"fullName":"Amine Bouzid","phone":"0551234567","wilayaCode":16,"communeName":"Bab Ezzouar"},
                  "deliveryType":"home","productList":"Sneakers x1","codAmount":4500}}
        """, call.Body);
});

await Test("every optional order field is sent in camelCase, and credential keys stay as typed", async () =>
{
    var fake = Fake.Ok("""{"trackingNumber":"T1"}""");
    var client = new DzshipClient("x", new Dictionary<string, string> { ["GUID"] = "g" },
        new DzshipOptions { BaseUrl = "https://a.ecotrack.dz", TimeoutMs = 5000 }, fake.Client);
    await client.CreateOrderAsync(new DzshipOrder
    {
        Reference = "ORD-1",
        Recipient = new DzshipRecipient
        {
            FullName = "أمين", Phone = "0551234567", PhoneAlt = "0661234567",
            WilayaCode = 16, CommuneName = "Bab Ezzouar", AddressLine = "Bt 4",
        },
        DeliveryType = "stopdesk", StopDeskId = "D1", ProductList = "x", CodAmount = 0,
        WeightKg = 1.5m, DeclaredValue = 100, FreeShipping = false, IsExchange = true,
        HasOpenPackage = true, Notes = "n",
    });
    Json("""
        {"courier":"x","credentials":{"GUID":"g"},"options":{"baseUrl":"https://a.ecotrack.dz","timeoutMs":5000},
         "order":{"reference":"ORD-1",
           "recipient":{"fullName":"أمين","phone":"0551234567","phoneAlt":"0661234567","wilayaCode":16,"communeName":"Bab Ezzouar","addressLine":"Bt 4"},
           "deliveryType":"stopdesk","stopDeskId":"D1","productList":"x","codAmount":0,"weightKg":1.5,"declaredValue":100,
           "freeShipping":false,"isExchange":true,"hasOpenPackage":true,"notes":"n"}}
        """, fake.Calls.Single().Body);
});

await Test("empty credentials and options are left out", async () =>
{
    var fake = Fake.Ok("""{"status":"in_transit"}""");
    await new DzshipClient("sandbox", httpClient: fake.Client).TrackAsync("A");
    await new DzshipClient("sandbox", new Dictionary<string, string>(), new DzshipOptions(), fake.Client).TrackAsync("A");
    foreach (var call in fake.Calls) Json("""{"courier":"sandbox","trackingNumber":"A"}""", call.Body);
});

await Test("track, rates, desks, label and cancel hit their own routes", async () =>
{
    var fake = new Fake((request, _) => Task.FromResult(Reply(200,
        request.RequestUri!.AbsolutePath == "/v1/desks" ? "[]" : "{}")));
    var client = new DzshipClient("sandbox", httpClient: fake.Client);
    await client.TrackAsync("T1");
    await client.RatesAsync(new DzshipRatesQuery { ToWilaya = 31, DeliveryType = "home" });
    await client.RatesAsync(new DzshipRatesQuery
    {
        FromWilaya = 16, ToWilaya = 31, ToCommune = "Oran", DeliveryType = "stopdesk", Tier = "economic", CodAmount = 5,
    });
    await client.DesksAsync(31);
    await client.LabelAsync("T1");
    await client.CancelAsync("T1");

    var expected = new (string Path, string Body)[]
    {
        ("/v1/track", """{"courier":"sandbox","trackingNumber":"T1"}"""),
        ("/v1/rates", """{"courier":"sandbox","query":{"toWilaya":31,"deliveryType":"home"}}"""),
        ("/v1/rates", """{"courier":"sandbox","query":{"fromWilaya":16,"toWilaya":31,"toCommune":"Oran","deliveryType":"stopdesk","tier":"economic","codAmount":5}}"""),
        ("/v1/desks", """{"courier":"sandbox","wilayaCode":31}"""),
        ("/v1/label", """{"courier":"sandbox","trackingNumber":"T1"}"""),
        ("/v1/cancel", """{"courier":"sandbox","trackingNumber":"T1"}"""),
    };
    Equal(expected.Length, fake.Calls.Count);
    for (var i = 0; i < expected.Length; i++)
    {
        Equal("POST", fake.Calls[i].Method);
        Equal(Base + expected[i].Path, fake.Calls[i].Url);
        Json(expected[i].Body, fake.Calls[i].Body);
    }
});

await Test("the gateway can be overridden", async () =>
{
    var fake = Fake.Ok("{}");
    await new DzshipClient("sandbox", httpClient: fake.Client, gateway: "http://localhost:9/base/").TrackAsync("A");
    Equal("http://localhost:9/base/v1/track", fake.Calls.Single().Url);
});

await Test("lookup query strings", async () =>
{
    var fake = new Fake((request, _) => Task.FromResult(Reply(200,
        request.RequestUri!.Query.Contains("code=") ? "{}" : "[]")));
    var lookup = new DzshipReference(fake.Client);
    await lookup.GetCouriersAsync();
    await lookup.GetCouriersAsync("rocket");
    await lookup.GetCouriersAsync(platform: "ecotrack");
    await lookup.GetCouriersAsync("a&b=c", "ecotrack");
    await lookup.GetWilayasAsync();
    await lookup.GetWilayasAsync("");
    await lookup.GetWilayasAsync("وهران");
    await lookup.GetWilayasAsync(all: true);
    await lookup.GetWilayasAsync("oran", all: true);
    await lookup.GetWilayaAsync(16);
    await lookup.GetWilayaAsync(60, all: true);
    await lookup.GetCommunesAsync();
    await lookup.GetCommunesAsync(16);
    await lookup.GetCommunesAsync(search: "باب");
    await lookup.GetCommunesAsync(16, "el marsa");

    var expected = new[]
    {
        "/v1/couriers", "/v1/couriers?q=rocket", "/v1/couriers?platform=ecotrack",
        "/v1/couriers?q=a%26b%3Dc&platform=ecotrack",
        "/v1/wilayas", "/v1/wilayas", "/v1/wilayas?q=%D9%88%D9%87%D8%B1%D8%A7%D9%86", "/v1/wilayas?all=1",
        "/v1/wilayas?q=oran&all=1", "/v1/wilayas?code=16", "/v1/wilayas?code=60&all=1",
        "/v1/communes", "/v1/communes?wilaya=16", "/v1/communes?q=%D8%A8%D8%A7%D8%A8",
        "/v1/communes?wilaya=16&q=el%20marsa",
    };
    Equal(string.Join("\n", expected.Select(p => Base + p)), string.Join("\n", fake.Calls.Select(c => c.Url)));
    Check(fake.Calls.All(c => c.Method == "GET" && c.Body is null), "lookups are GETs without a body");
});

// ---- responses ----

await Test("a created order is parsed, and unknown fields are kept", async () =>
{
    var fake = Fake.Ok("""{"trackingNumber":"T1","courierReference":"C","labelUrl":"u","status":"brand_new","reference":"R","later":{"a":1}}""");
    var created = await new DzshipClient("sandbox", httpClient: fake.Client).CreateOrderAsync(Order());
    Equal("T1", created.TrackingNumber);
    Equal("C", created.CourierReference);
    Equal("u", created.LabelUrl);
    Equal("brand_new", created.Status);
    Equal("R", created.Reference);
    Equal(1, created.Extra!["later"].GetProperty("a").GetInt32());
});

await Test("tracking and rates are parsed", async () =>
{
    var fake = new Fake((request, _) => Task.FromResult(Reply(200, request.RequestUri!.AbsolutePath == "/v1/track"
        ? """{"trackingNumber":"T","status":"teleported","events":[{"status":"created","rawStatus":"Créé","timestamp":"not a date","raw":{}}],"raw":{}}"""
        : """{"deliveryFee":600.5,"returnFee":300,"codFee":10,"total":610.5,"currency":"DZD","deliveryType":"home","estimatedDays":2}""")));
    var client = new DzshipClient("sandbox", httpClient: fake.Client);
    var tracking = await client.TrackAsync("T");
    Equal("teleported", tracking.Status);
    Equal("Créé", tracking.Events.Single().RawStatus);
    Equal("not a date", tracking.Events.Single().Timestamp);
    Check(tracking.Extra!.ContainsKey("raw") && tracking.Events[0].Extra!.ContainsKey("raw"), "raw is kept");
    var rate = await client.RatesAsync(new DzshipRatesQuery { ToWilaya = 31, DeliveryType = "home" });
    Equal(600.5m, rate.DeliveryFee);
    Equal(300m, rate.ReturnFee);
    Equal(10m, rate.CodFee);
    Equal(610.5m, rate.Total);
    Equal("DZD", rate.Currency);
    Equal(2m, rate.EstimatedDays);
});

await Test("desks are parsed", async () =>
{
    var fake = Fake.Ok("""[{"id":"SBX-31","name":"Desk","wilayaCode":31,"communeName":"Oran","address":"A","hours":"9-5"},{"id":"2","name":"B","wilayaCode":31}]""");
    var desks = await new DzshipClient("sandbox", httpClient: fake.Client).DesksAsync(31);
    Equal(2, desks.Count);
    Equal("SBX-31", desks[0].Id);
    Equal(31, desks[0].WilayaCode);
    Equal("Oran", desks[0].CommuneName);
    Equal("A", desks[0].Address);
    Equal("9-5", desks[0].Extra!["hours"].GetString());
    Equal(null, desks[1].CommuneName);
});

await Test("labels: pdf and zpl decode to bytes, a url label does not", async () =>
{
    async Task<DzshipLabel> Label(string json) =>
        await new DzshipClient("sandbox", httpClient: Fake.Ok(json).Client).LabelAsync("T");

    var pdf = await Label("""{"trackingNumber":"T","format":"pdf","data":"JVBERi0="}""");
    Equal("%PDF-", Encoding.ASCII.GetString(pdf.GetBytes()!));
    var zpl = await Label("""{"trackingNumber":"T","format":"zpl","data":"XlhB"}""");
    Equal("^XA", Encoding.ASCII.GetString(zpl.GetBytes()!));
    var url = await Label("""{"trackingNumber":"T","format":"url","data":"https://x/l","url":"https://x/l"}""");
    Equal(null, url.GetBytes());
    Equal("https://x/l", url.Url);
});

await Test("cancel and lookup results are parsed", async () =>
{
    var client = new DzshipClient("sandbox", httpClient: Fake.Ok("""{"trackingNumber":"T","cancelled":true}""").Client);
    Check((await client.CancelAsync("T")).Cancelled, "cancelled");

    var wilaya = await new DzshipReference(Fake.Ok(
        """{"code":60,"nameAr":"بريكة","nameFr":"Barika","isDeepSouth":false,"communeCount":8,"courierSupported":false,"shipAs":5}""").Client)
        .GetWilayaAsync(60, all: true);
    Equal("بريكة", wilaya.NameAr);
    Equal(5, wilaya.ShipAs);
    Equal(8, wilaya.CommuneCount);

    var courier = (await new DzshipReference(Fake.Ok(
        """[{"key":"ecotrack","name":"E","platform":"ecotrack","requiredCredentials":["token"],"capabilities":{"label":true},"requiresBaseUrl":true,"baseUrlSuffixes":[".ecotrack.dz"]}]""").Client)
        .GetCouriersAsync()).Single();
    Equal("token", courier.RequiredCredentials.Single());
    Check(courier.Capabilities["label"] && courier.RequiresBaseUrl, "capabilities");

    var commune = (await new DzshipReference(Fake.Ok(
        """[{"wilayaCode":16,"nameFr":"Bab Ezzouar","nameAr":"باب الزوار","gazetteName":"G","shipAs":5}]""").Client)
        .GetCommunesAsync(16)).Single();
    Equal("Bab Ezzouar", commune.NameFr);
    Equal("G", commune.GazetteName);
});

// ---- errors ----

async Task<DzshipException> Fails(int status, string body, Action<HttpResponseMessage>? with = null)
{
    var fake = new Fake((_, _) =>
    {
        var response = Reply(status, body);
        with?.Invoke(response);
        return Task.FromResult(response);
    });
    var error = await Throws<DzshipException>(() => new DzshipClient("sandbox", httpClient: fake.Client).CreateOrderAsync(Order()));
    Equal(1, fake.Calls.Count); // never retried
    return error;
}

await Test("400 carries the code, message and fields", async () =>
{
    var e = await Fails(400, """{"error":{"code":"VALIDATION_ERROR","message":"Request validation failed","fields":{"order.recipient.phone":"bad"}}}""");
    Equal(400, e.Status);
    Equal("VALIDATION_ERROR", e.Code);
    Equal("Request validation failed", e.Message);
    Equal("bad", e.Fields!["order.recipient.phone"]);
    Equal(null, e.RetryAfter);
});

await Test("424 carries the courier's reason", async () =>
{
    var e = await Fails(424, """{"error":{"code":"COURIER_ERROR","message":"[x] the token was refused"}}""");
    Equal(424, e.Status);
    Equal("COURIER_ERROR", e.Code);
    Equal("[x] the token was refused", e.Message);
    Equal(null, e.Fields);
});

await Test("429 carries Retry-After, in seconds or as a date", async () =>
{
    const string body = """{"error":{"code":"rate_limited","message":"slow down"}}""";
    var seconds = await Fails(429, body, r => r.Headers.TryAddWithoutValidation("Retry-After", "17"));
    Equal("rate_limited", seconds.Code);
    Equal(TimeSpan.FromSeconds(17), seconds.RetryAfter);
    var date = await Fails(429, body, r => r.Headers.TryAddWithoutValidation("Retry-After", DateTimeOffset.UtcNow.AddMinutes(2).ToString("R")));
    Check(date.RetryAfter > TimeSpan.FromSeconds(60) && date.RetryAfter <= TimeSpan.FromSeconds(120), $"date: {date.RetryAfter}");
    var past = await Fails(429, body, r => r.Headers.TryAddWithoutValidation("Retry-After", DateTimeOffset.UtcNow.AddMinutes(-2).ToString("R")));
    Equal(TimeSpan.Zero, past.RetryAfter); // a negative wait would make Task.Delay throw
});

await Test("an error body that is not the JSON envelope still throws DzshipException", async () =>
{
    foreach (var body in new[] { "<html>0551234567 secret</html>", "", "[1]", """{"error":"text"}""", """{"error":{"code":5,"fields":[1]}}""", "null" })
    {
        var e = await Fails(503, body);
        Equal(503, e.Status);
        Equal("http_503", e.Code);
        Equal("Request failed with HTTP 503", e.Message);
        Equal(null, e.Fields);
        Check(!e.ToString().Contains("secret"), "the raw body is not quoted");
    }
});

await Test("a redirect is an error", async () => Equal("http_307", (await Fails(307, "")).Code));

await Test("an unreadable success is invalid_response, so a create is not taken as done or failed", async () =>
{
    foreach (var body in new[] { "<html>", "", "null", "[]", "{}", """{"trackingNumber":"T","status":""" })
    {
        var e = await Fails(200, body);
        Equal(200, e.Status);
        Equal("invalid_response", e.Code);
    }
});

await Test("a failure to connect is status 0, and the message holds no request data", async () =>
{
    foreach (var thrown in new Exception[] { new HttpRequestException("refused"), new InvalidOperationException("from a delegating handler") })
    {
        var fake = new Fake((_, _) => Task.FromException<HttpResponseMessage>(thrown));
        var client = new DzshipClient("x", new Dictionary<string, string> { ["token"] = "SECRET" }, httpClient: fake.Client);
        var e = await Throws<DzshipException>(() => client.CreateOrderAsync(Order()));
        Equal(0, e.Status);
        Equal("network_error", e.Code);
        Check(!e.ToString().Contains("SECRET") && !e.ToString().Contains("0551234567"), "no leak");
        Equal(1, fake.Calls.Count);
    }
});

// ---- timeout and cancellation ----

static async Task<HttpResponseMessage> Hang(HttpRequestMessage request, CancellationToken token)
{
    await Task.Delay(Timeout.Infinite, token);
    throw new InvalidOperationException("unreachable");
}

await Test("a timeout is a DzshipException with status 0", async () =>
{
    var fake = new Fake(Hang);
    var client = new DzshipClient("sandbox", httpClient: fake.Client, timeout: TimeSpan.FromMilliseconds(50));
    var e = await Throws<DzshipException>(() => client.CreateOrderAsync(Order()));
    Equal(0, e.Status);
    Equal("timeout", e.Code);
    Equal(1, fake.Calls.Count);
});

await Test("the timeout covers reading the body", async () =>
{
    var fake = new Fake((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StalledContent() }));
    // HttpClient buffers the body inside SendAsync, so this exercises the same token.
    var client = new DzshipClient("sandbox", httpClient: fake.Client, timeout: TimeSpan.FromMilliseconds(50));
    Equal("timeout", (await Throws<DzshipException>(() => client.TrackAsync("T"))).Code);
});

await Test("the passed client's own shorter timeout is also a timeout", async () =>
{
    var fake = new Fake(Hang);
    fake.Client.Timeout = TimeSpan.FromMilliseconds(50);
    var e = await Throws<DzshipException>(() => new DzshipClient("sandbox", httpClient: fake.Client).TrackAsync("T"));
    Equal("timeout", e.Code);
});

await Test("cancelling the caller's token stays an OperationCanceledException", async () =>
{
    var fake = new Fake(Hang);
    var client = new DzshipClient("sandbox", httpClient: fake.Client);
    var lookup = new DzshipReference(fake.Client);
    foreach (var run in new Func<CancellationToken, Task>[]
    {
        t => client.CreateOrderAsync(Order(), t),
        t => client.TrackAsync("T", t),
        t => client.RatesAsync(new DzshipRatesQuery { ToWilaya = 1, DeliveryType = "home" }, t),
        t => client.DesksAsync(1, t),
        t => client.LabelAsync("T", t),
        t => client.CancelAsync("T", t),
        t => lookup.GetCouriersAsync(cancellationToken: t),
        t => lookup.GetWilayasAsync(cancellationToken: t),
        t => lookup.GetWilayaAsync(1, cancellationToken: t),
        t => lookup.GetCommunesAsync(cancellationToken: t),
    })
    {
        using var later = new CancellationTokenSource(30);
        var e = await Throws<OperationCanceledException>(() => run(later.Token));
        Check(e.CancellationToken == later.Token, "carries the caller's token");
        await Throws<OperationCanceledException>(() => run(new CancellationToken(canceled: true)));
    }
});

// ---- HttpClient and arguments ----

await Test("a passed-in HttpClient is not reconfigured", async () =>
{
    var fake = Fake.Ok("{}");
    await new DzshipClient("sandbox", httpClient: fake.Client).TrackAsync("T");
    Equal(null, fake.Client.BaseAddress);
    Check(!fake.Client.DefaultRequestHeaders.Any(), "no default headers added");
    Equal(TimeSpan.FromSeconds(100), fake.Client.Timeout);
});

await Test("a courier is required, and the timeout must be positive", async () =>
{
    await Throws<ArgumentException>(() => Task.FromResult(new DzshipClient("")));
    await Throws<ArgumentException>(() => Task.FromResult(new DzshipClient(" ")));
    await Throws<ArgumentOutOfRangeException>(() => Task.FromResult(new DzshipClient("sandbox", timeout: TimeSpan.Zero)));
    await Throws<ArgumentOutOfRangeException>(() => Task.FromResult(new DzshipReference(timeout: TimeSpan.FromSeconds(-1))));
    await Throws<ArgumentNullException>(() => new DzshipClient("sandbox").CreateOrderAsync(null!));
});

Console.WriteLine($"\n{total - failures}/{total} offline tests passed on .NET {Environment.Version}");

if (args.Contains("--live"))
{
    Console.WriteLine("\nLive smoke test, sandbox courier only:");
    var client = new DzshipClient("sandbox"); // the shared HttpClient, no credentials
    var lookup = new DzshipReference();
    var tracking = "";
    await Test("live create", async () =>
    {
        var created = await client.CreateOrderAsync(Order());
        tracking = created.TrackingNumber;
        Console.WriteLine($"      {created.TrackingNumber} {created.Status}");
    });
    await Test("live track", async () =>
    {
        var result = await client.TrackAsync(tracking);
        Check(result.Events.Count > 0, "events");
        Console.WriteLine($"      {result.Status}, {result.Events.Count} events");
    });
    await Test("live rates", async () =>
    {
        var rate = await client.RatesAsync(new DzshipRatesQuery { ToWilaya = 31, DeliveryType = "home" });
        Check(rate.Total > 0, "total");
        Console.WriteLine($"      {rate.Total} {rate.Currency}");
    });
    await Test("live desks", async () =>
    {
        var desks = await client.DesksAsync(31);
        Check(desks.Count > 0 && desks[0].Id.Length > 0, "a desk");
        Console.WriteLine($"      {desks.Count} desk(s), first {desks[0].Id}");
    });
    await Test("live label", async () =>
    {
        var label = await client.LabelAsync(tracking);
        var bytes = label.GetBytes()!;
        Equal("%PDF", Encoding.ASCII.GetString(bytes, 0, 4));
        Console.WriteLine($"      {label.Format}, {bytes.Length} bytes");
    });
    await Test("live cancel", async () => Check((await client.CancelAsync(tracking)).Cancelled, "cancelled"));
    await Test("live lookups", async () =>
    {
        var couriers = await lookup.GetCouriersAsync();
        var wilayas = await lookup.GetWilayasAsync();
        var all = await lookup.GetWilayasAsync(all: true);
        var one = await lookup.GetWilayaAsync(16);
        var arabic = await lookup.GetWilayasAsync("وهران");
        var communes = await lookup.GetCommunesAsync(16, "bab");
        Equal(58, wilayas.Count);
        Equal(69, all.Count);
        Equal(16, one.Code);
        Equal(31, arabic[0].Code);
        Check(couriers.Count > 0 && communes.Count > 0, "lists");
        Console.WriteLine($"      {couriers.Count} couriers, {wilayas.Count}/{all.Count} wilayas, {communes.Count} communes match 'bab'");
    });
    await Test("live error mapping", async () =>
    {
        var e = await Throws<DzshipException>(() => new DzshipClient("no-such-courier").TrackAsync("x"));
        Equal(400, e.Status);
        Equal("CONFIGURATION_ERROR", e.Code);
    });
    Console.WriteLine($"\n{total - failures}/{total} tests passed including live");
}

return failures == 0 ? 0 : 1;

// ---- helpers ----

static DzshipOrder Order() => new()
{
    Recipient = new DzshipRecipient { FullName = "Amine Bouzid", Phone = "0551234567", WilayaCode = 16, CommuneName = "Bab Ezzouar" },
    DeliveryType = "home",
    ProductList = "Sneakers x1",
    CodAmount = 4500,
};

static HttpResponseMessage Reply(int status, string body) =>
    new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

static void Check(bool condition, string what)
{
    if (!condition) throw new Exception("check failed: " + what);
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected <{expected}>, got <{actual}>");
}

static void Json(string expected, string? actual)
{
    if (actual is null || !JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)))
        throw new Exception($"expected JSON {expected}\n      got {actual}");
}

static async Task<T> Throws<T>(Func<Task> run) where T : Exception
{
    try
    {
        await run();
    }
    catch (T e)
    {
        return e;
    }
    catch (Exception e)
    {
        throw new Exception($"expected {typeof(T).Name}, got {e.GetType().Name}: {e.Message}");
    }
    throw new Exception($"expected {typeof(T).Name}, nothing was thrown");
}

sealed record Call(string Method, string Url, string? Body, string? ContentType, string UserAgent);

sealed class Fake : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _reply;
    public List<Call> Calls { get; } = new();
    public HttpClient Client { get; }

    public Fake(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply)
    {
        _reply = reply;
        Client = new HttpClient(this);
    }

    public static Fake Ok(string body) => new((_, _) => Task.FromResult(
        new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") }));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls.Add(new Call(
            request.Method.Method,
            request.RequestUri!.AbsoluteUri,
            request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken),
            request.Content?.Headers.ContentType?.MediaType,
            request.Headers.UserAgent.ToString()));
        return await _reply(request, cancellationToken);
    }
}

sealed class StalledContent : HttpContent
{
    protected override Task SerializeToStreamAsync(System.IO.Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override Task SerializeToStreamAsync(System.IO.Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
        Task.Delay(Timeout.Infinite, cancellationToken);

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}
