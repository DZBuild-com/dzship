// dzship — .NET client for the free Algerian shipping API at freeship.dzbuild.com.
//
// Single file, no NuGet packages: only the .NET base library. Copy it into a project.
// Tested on .NET 10 and .NET 11.
//
// Docs: https://freeship.dzbuild.com · guides: https://github.com/DZBuild-com/dzship
//
//   var client = new DzshipClient("yalidine",
//       new Dictionary<string, string> { ["apiId"] = id, ["apiToken"] = token },
//       new DzshipOptions { FromWilaya = 16 });
//   var parcel = await client.CreateOrderAsync(new DzshipOrder
//   {
//       Recipient = new DzshipRecipient
//       {
//           FullName = "Amine Bouzid", Phone = "0551234567", WilayaCode = 16, CommuneName = "Bab Ezzouar",
//       },
//       DeliveryType = "home", ProductList = "Sneakers Air x1", CodAmount = 4500,
//   }, cancellationToken);
//
// Call it from a server only: courier credentials create parcels on your account.
//
// Nothing is retried. If you pass an HttpClient that has a resilience handler, turn its retries off
// for POST (AddStandardResilienceHandler: options.Retry.DisableForUnsafeHttpMethods()),
// or one create can become two parcels.
//
// Reading JSON uses reflection, so this file is not safe to trim or compile with Native AOT.

#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Dzship;

/// <summary>A client bound to one courier account.</summary>
public sealed class DzshipClient
{
    public const string DefaultGateway = "https://freeship.dzbuild.com";

    private readonly string _courier;
    private readonly Dictionary<string, string>? _credentials;
    private readonly DzshipOptions? _options;
    private readonly DzshipTransport _transport;

    /// <param name="courier">Courier key, e.g. "yalidine". "sandbox" creates nothing and needs no credentials.</param>
    /// <param name="credentials">Your courier account fields, sent with each call and never stored by the API.</param>
    /// <param name="options">FromWilaya, BaseUrl (generic "ecotrack" only), TimeoutMs.</param>
    /// <param name="httpClient">For example one from IHttpClientFactory. It is not reconfigured.</param>
    /// <param name="timeout">Per call, 30 seconds by default. A shorter HttpClient.Timeout still applies.</param>
    public DzshipClient(string courier, IReadOnlyDictionary<string, string>? credentials = null, DzshipOptions? options = null,
        HttpClient? httpClient = null, string gateway = DefaultGateway, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(courier)) throw new ArgumentException("A courier key is required.", nameof(courier));
        _courier = courier;
        if (credentials is { Count: > 0 }) _credentials = new Dictionary<string, string>(credentials);
        _options = options;
        _transport = new DzshipTransport(httpClient, gateway, timeout);
    }

    /// <summary>Create a parcel on your courier account.</summary>
    /// <remarks>
    /// <para><b>A failure does not always mean no parcel was created.</b> The outcome is unknown after a
    /// <see cref="DzshipException"/> with Status 0 (timeout or network error), code HTTP_ERROR, code
    /// invalid_response or a 5xx status, and after your token is cancelled once the request has left.</para>
    /// <para>Do not resend blindly: a second create can ship a second parcel. No API call looks a parcel up
    /// by your reference, so check the courier's dashboard first. Send your own Reference to find it there.</para>
    /// </remarks>
    public async Task<DzshipCreatedOrder> CreateOrderAsync(DzshipOrder order, CancellationToken cancellationToken = default)
    {
        if (order is null) throw new ArgumentNullException(nameof(order));
        var created = await PostAsync<DzshipCreatedOrder>("/v1/orders", body => body["order"] = order, cancellationToken).ConfigureAwait(false);
        // A success without a tracking number is as unreadable as a broken body.
        if (string.IsNullOrEmpty(created.TrackingNumber)) throw DzshipTransport.InvalidResponse(200);
        return created;
    }

    /// <summary>The status of a parcel and its events, oldest first.</summary>
    public Task<DzshipTracking> TrackAsync(string trackingNumber, CancellationToken cancellationToken = default) =>
        PostAsync<DzshipTracking>("/v1/track", body => body["trackingNumber"] = trackingNumber, cancellationToken);

    /// <summary>Delivery and return fees for a route.</summary>
    public Task<DzshipRate> RatesAsync(DzshipRatesQuery query, CancellationToken cancellationToken = default) =>
        PostAsync<DzshipRate>("/v1/rates", body => body["query"] = query, cancellationToken);

    /// <summary>The stop desks of one wilaya. Ship to one with its Id as StopDeskId and its CommuneName.</summary>
    public Task<IReadOnlyList<DzshipDesk>> DesksAsync(int wilayaCode, CancellationToken cancellationToken = default) =>
        PostAsync<IReadOnlyList<DzshipDesk>>("/v1/desks", body => body["wilayaCode"] = wilayaCode, cancellationToken);

    /// <summary>The courier's label. Terminal Delivery takes the CourierReference of the created parcel instead.</summary>
    public Task<DzshipLabel> LabelAsync(string trackingNumber, CancellationToken cancellationToken = default) =>
        PostAsync<DzshipLabel>("/v1/label", body => body["trackingNumber"] = trackingNumber, cancellationToken);

    /// <summary>Cancel a parcel the courier has not collected yet.</summary>
    public Task<DzshipCancellation> CancelAsync(string trackingNumber, CancellationToken cancellationToken = default) =>
        PostAsync<DzshipCancellation>("/v1/cancel", body => body["trackingNumber"] = trackingNumber, cancellationToken);

    private Task<T> PostAsync<T>(string path, Action<Dictionary<string, object>> payload, CancellationToken cancellationToken) where T : class
    {
        var body = new Dictionary<string, object> { ["courier"] = _courier };
        if (_credentials is not null) body["credentials"] = _credentials;
        if (_options is { } o && (o.BaseUrl is not null || o.FromWilaya is not null || o.TimeoutMs is not null)) body["options"] = o;
        payload(body);
        return _transport.SendAsync<T>(HttpMethod.Post, path, body, cancellationToken);
    }
}

/// <summary>Couriers, wilayas and communes. No credentials needed. The data changes rarely: cache it.</summary>
public sealed class DzshipReference
{
    private readonly DzshipTransport _transport;

    public DzshipReference(HttpClient? httpClient = null, string gateway = DzshipClient.DefaultGateway, TimeSpan? timeout = null) =>
        _transport = new DzshipTransport(httpClient, gateway, timeout);

    /// <summary>Every courier, or those matching a search (name, key, alias) or a platform.</summary>
    public Task<IReadOnlyList<DzshipCourier>> GetCouriersAsync(string? search = null, string? platform = null, CancellationToken cancellationToken = default) =>
        GetAsync<IReadOnlyList<DzshipCourier>>("/v1/couriers", cancellationToken, ("q", search), ("platform", platform));

    /// <summary>The 58 wilayas couriers deliver to, or all 69 of 2026 with <paramref name="all"/>. Search in French or Arabic.</summary>
    public Task<IReadOnlyList<DzshipWilaya>> GetWilayasAsync(string? search = null, bool all = false, CancellationToken cancellationToken = default) =>
        GetAsync<IReadOnlyList<DzshipWilaya>>("/v1/wilayas", cancellationToken, ("q", search), ("all", all ? "1" : null));

    /// <summary>One wilaya by code. Codes 59 to 69 carry ShipAs, the code to send to the courier.</summary>
    public Task<DzshipWilaya> GetWilayaAsync(int code, bool all = false, CancellationToken cancellationToken = default) =>
        GetAsync<DzshipWilaya>("/v1/wilayas", cancellationToken, ("code", code.ToString(CultureInfo.InvariantCulture)), ("all", all ? "1" : null));

    /// <summary>Communes in the spelling courier APIs expect. A search returns at most 100.</summary>
    public Task<IReadOnlyList<DzshipCommune>> GetCommunesAsync(int? wilaya = null, string? search = null, CancellationToken cancellationToken = default) =>
        GetAsync<IReadOnlyList<DzshipCommune>>("/v1/communes", cancellationToken, ("wilaya", wilaya?.ToString(CultureInfo.InvariantCulture)), ("q", search));

    private Task<T> GetAsync<T>(string path, CancellationToken cancellationToken, params (string Name, string? Value)[] query) where T : class
    {
        var separator = '?';
        foreach (var (name, value) in query)
        {
            if (string.IsNullOrEmpty(value)) continue;
            path += separator + name + "=" + Uri.EscapeDataString(value);
            separator = '&';
        }
        return _transport.SendAsync<T>(HttpMethod.Get, path, null, cancellationToken);
    }
}

/// <summary>Any failed call, except a cancellation you asked for.</summary>
public sealed class DzshipException : Exception
{
    /// <summary>HTTP status, or 0 for a network failure or a timeout.</summary>
    public int Status { get; }

    /// <summary>VALIDATION_ERROR, invalid_phone, COURIER_ERROR, rate_limited, NOT_SUPPORTED… from the API,
    /// or timeout, network_error, invalid_response, http_503… from this client.</summary>
    public string Code { get; }

    /// <summary>Errors per field. The server's text may repeat what you sent: think before logging it.</summary>
    public IReadOnlyDictionary<string, string>? Fields { get; }

    /// <summary>How long to wait, when the server says.</summary>
    public TimeSpan? RetryAfter { get; }

    public DzshipException(int status, string code, string message, IReadOnlyDictionary<string, string>? fields = null,
        TimeSpan? retryAfter = null, Exception? innerException = null) : base(message, innerException)
    {
        Status = status;
        Code = code;
        Fields = fields;
        RetryAfter = retryAfter;
    }
}

internal sealed class DzshipTransport
{
    private static readonly HttpClient Shared = new(new SocketsHttpHandler
    {
        // A followed redirect would send credentials, and the order, a second time.
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5), // picks up DNS changes
    })
    {
        Timeout = Timeout.InfiniteTimeSpan, // each call sets its own
    };

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly string _gateway;
    private readonly TimeSpan _timeout;

    public DzshipTransport(HttpClient? httpClient, string gateway, TimeSpan? timeout)
    {
        _http = httpClient ?? Shared;
        _gateway = gateway.TrimEnd('/');
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        if (_timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout), "The timeout must be positive.");
    }

    public static DzshipException InvalidResponse(int status) =>
        new(status, "invalid_response", $"The dzship gateway answered HTTP {status} with a body that could not be read.");

    public async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(method, _gateway + path);
        request.Headers.UserAgent.ParseAdd("dzship-dotnet/1.0");
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json");

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_timeout);

        int status;
        TimeSpan? retryAfter;
        byte[] bytes;
        try
        {
            using var response = await _http.SendAsync(request, limit.Token).ConfigureAwait(false);
            status = (int)response.StatusCode;
            retryAfter = response.Headers.RetryAfter is { } header
                ? header.Delta ?? (header.Date - DateTimeOffset.UtcNow)
                : null;
            if (retryAfter < TimeSpan.Zero) retryAfter = TimeSpan.Zero;
            bytes = await response.Content.ReadAsByteArrayAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // Yours first: if you cancelled, it is not a timeout or a network error.
            if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
            if (e is OperationCanceledException)
                throw new DzshipException(0, "timeout", "The dzship gateway did not answer in time.", innerException: e);
            // Everything else, so that what a delegating handler throws is still a DzshipException.
            throw new DzshipException(0, "network_error", "Could not reach the dzship gateway.", innerException: e);
        }

        if (status is < 200 or > 299) throw Error(status, bytes, retryAfter);
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw InvalidResponse(status);
        }
        catch (JsonException)
        {
            throw InvalidResponse(status); // the parser's message can quote the body
        }
    }

    // Takes only what the error envelope names; a body in any other shape is never quoted.
    private static DzshipException Error(int status, byte[] bytes, TimeSpan? retryAfter)
    {
        string? code = null, message = null;
        Dictionary<string, string>? fields = null;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object)
            {
                code = Text(error, "code");
                message = Text(error, "message");
                if (error.TryGetProperty("fields", out var list) && list.ValueKind == JsonValueKind.Object)
                {
                    fields = new Dictionary<string, string>();
                    foreach (var field in list.EnumerateObject()) fields[field.Name] = field.Value.ToString();
                }
            }
        }
        catch (JsonException)
        {
            // An HTML page from a proxy, or nothing at all: the status says it.
        }
        return new DzshipException(status, code ?? $"http_{status}", message ?? $"Request failed with HTTP {status}", fields, retryAfter);

        static string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}

/// <summary>Adapter settings, sent as "options".</summary>
public sealed class DzshipOptions
{
    public string? BaseUrl { get; set; }
    public int? FromWilaya { get; set; }
    public int? TimeoutMs { get; set; }
}

public sealed class DzshipRecipient
{
    public required string FullName { get; set; }
    public required string Phone { get; set; }
    public string? PhoneAlt { get; set; }
    public required int WilayaCode { get; set; } // 1 to 58: for 59 to 69 send ShipAs
    public required string CommuneName { get; set; }
    public string? AddressLine { get; set; }
}

/// <summary>A parcel to create. The API checks the limits: see docs/endpoints.md.</summary>
public sealed class DzshipOrder
{
    public string? Reference { get; set; }
    public required DzshipRecipient Recipient { get; set; }
    public required string DeliveryType { get; set; } // "home" or "stopdesk"
    public string? StopDeskId { get; set; }
    public required string ProductList { get; set; }
    public required int CodAmount { get; set; } // whole DZD, 0 for a prepaid parcel
    public decimal? WeightKg { get; set; }
    public int? DeclaredValue { get; set; }
    public bool? FreeShipping { get; set; }
    public bool? IsExchange { get; set; }
    public bool? HasOpenPackage { get; set; }
    public string? Notes { get; set; }
}

public sealed class DzshipRatesQuery
{
    public int? FromWilaya { get; set; }
    public required int ToWilaya { get; set; }
    public string? ToCommune { get; set; }
    public required string DeliveryType { get; set; }
    public string? Tier { get; set; }
    public int? CodAmount { get; set; }
}

/// <summary>Base of every response. Fields added to the API later are kept in <see cref="Extra"/>.</summary>
public abstract class DzshipResponse
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class DzshipCreatedOrder : DzshipResponse
{
    public string TrackingNumber { get; set; } = "";
    public string? CourierReference { get; set; }
    public string? LabelUrl { get; set; }
    public string Status { get; set; } = "";
    public string? Reference { get; set; }
}

public sealed class DzshipEvent : DzshipResponse
{
    public string Status { get; set; } = "";
    public string RawStatus { get; set; } = "";
    public string Timestamp { get; set; } = "";
}

public sealed class DzshipTracking : DzshipResponse
{
    public string TrackingNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public IReadOnlyList<DzshipEvent> Events { get; set; } = Array.Empty<DzshipEvent>();
}

public sealed class DzshipRate : DzshipResponse
{
    public decimal DeliveryFee { get; set; }
    public decimal? ReturnFee { get; set; }
    public decimal? CodFee { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = "";
    public string DeliveryType { get; set; } = "";
    public decimal? EstimatedDays { get; set; }
}

public sealed class DzshipDesk : DzshipResponse
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int WilayaCode { get; set; }
    public string? CommuneName { get; set; }
    public string? Address { get; set; }
}

public sealed class DzshipLabel : DzshipResponse
{
    public string TrackingNumber { get; set; } = "";
    public string Format { get; set; } = "";
    public string Data { get; set; } = "";
    public string? Url { get; set; }
    /// <summary>The file for "pdf" and "zpl" labels. Null for a "url" label: open <see cref="Url"/> instead.</summary>
    public byte[]? GetBytes() => Format == "url" ? null : Convert.FromBase64String(Data);
}

public sealed class DzshipCancellation : DzshipResponse
{
    public string TrackingNumber { get; set; } = "";
    public bool Cancelled { get; set; }
}

public sealed class DzshipCourier : DzshipResponse
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Platform { get; set; }
    public IReadOnlyList<string> Aliases { get; set; } = Array.Empty<string>();
    public IReadOnlyList<string> RequiredCredentials { get; set; } = Array.Empty<string>();
    public IReadOnlyDictionary<string, bool> Capabilities { get; set; } = new Dictionary<string, bool>();
    public bool RequiresBaseUrl { get; set; }
    public IReadOnlyList<string> BaseUrlSuffixes { get; set; } = Array.Empty<string>();
}

public sealed class DzshipWilaya : DzshipResponse
{
    public int Code { get; set; }
    public string NameFr { get; set; } = "";
    public string NameAr { get; set; } = "";
    public bool IsDeepSouth { get; set; }
    public int CommuneCount { get; set; }
    public bool CourierSupported { get; set; }
    public int? ShipAs { get; set; }
}

public sealed class DzshipCommune : DzshipResponse
{
    public int WilayaCode { get; set; }
    public string NameFr { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? GazetteName { get; set; }
    public int? ShipAs { get; set; }
}
