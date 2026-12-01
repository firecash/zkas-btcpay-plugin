using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Zkas.Services;

public class ZkasGatewayException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>What the gateway's last wallet poll saw.</summary>
public record ZkasChainView(ulong TipDaaScore, bool WalletSynced, long ObservedAt, long ServerTime, string? LastError)
{
    /// <summary>Seconds since the gateway last read the chain, by the gateway's own clock.</summary>
    public long AgeSeconds => ObservedAt <= 0 ? long.MaxValue : Math.Max(0, ServerTime - ObservedAt);

    /// <summary>A reading BTCPay may settle on: the wallet is synced and the poll is recent.</summary>
    public bool IsFresh(long maxAgeSeconds) => WalletSynced && TipDaaScore > 0 && AgeSeconds <= maxAgeSeconds;
}

public record ZkasGatewayPayment(string TransactionId, ulong AmountSompi, ulong DaaScore);

public record ZkasGatewayInvoice(
    string Id,
    string OrderId,
    string Address,
    ulong AmountSompi,
    ulong RequiredBlueScore,
    long ExpiresAt,
    IReadOnlyList<ZkasGatewayPayment> Payments);

public record ZkasQueryResult(ZkasChainView Chain, IReadOnlyList<ZkasGatewayInvoice> Invoices);

/// <summary>
/// Client for one ZKas payment gateway (`zkas-gateway`). The gateway holds the merchant's viewing
/// key, derives one address per invoice and watches the wallet; BTCPay only ever sees addresses,
/// payments and the chain tip. Every field is parsed strictly: a malformed answer is an error,
/// never a default.
/// </summary>
public class ZkasGatewayClient
{
    readonly HttpClient _http;
    readonly Uri _baseUri;
    readonly string _apiKey;

    public ZkasGatewayClient(HttpClient http, Uri baseUri, string apiKey)
    {
        _http = http;
        _baseUri = baseUri.AbsoluteUri.EndsWith('/') ? baseUri : new Uri(baseUri.AbsoluteUri + "/");
        _apiKey = apiKey;
    }

    public async Task<ZkasGatewayInvoice> CreateInvoice(string orderId, ulong amountSompi, long expiresInSeconds,
        ulong requiredBlueScore, IDictionary<string, string> metadata, CancellationToken cancellationToken)
    {
        var body = new JObject
        {
            ["orderId"] = orderId,
            // A string: sompi amounts exceed what a JSON double holds exactly.
            ["amountSompi"] = amountSompi.ToString(CultureInfo.InvariantCulture),
            ["expiresIn"] = expiresInSeconds,
            ["requiredBlueScore"] = requiredBlueScore,
            ["metadata"] = JObject.FromObject(metadata),
        };
        var json = await Send(HttpMethod.Post, "api/v1/invoices", body, cancellationToken);
        return ParseInvoice(json);
    }

    public async Task<ZkasQueryResult> Query(IReadOnlyCollection<string> orderIds, CancellationToken cancellationToken)
    {
        var body = new JObject { ["orderIds"] = new JArray(orderIds) };
        var json = await Send(HttpMethod.Post, "api/v1/invoices/query", body, cancellationToken);
        var chain = ParseChain(json["chain"]);
        var invoices = (json["invoices"] as JArray ?? throw new ZkasGatewayException("query answer has no invoices array"))
            .Select(ParseInvoice).ToList();
        return new ZkasQueryResult(chain, invoices);
    }

    public async Task<(string Network, ZkasChainView Chain)> Status(CancellationToken cancellationToken)
    {
        var json = await Send(HttpMethod.Get, "api/v1/status", null, cancellationToken);
        var network = json.Value<string>("network") ?? throw new ZkasGatewayException("status answer has no network");
        return (network, ParseChain(json["chain"]));
    }

    async Task<JObject> Send(HttpMethod method, string path, JObject? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(_baseUri, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        if (body is not null)
            request.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new ZkasGatewayException($"gateway unreachable: {ex.Message}", ex);
        }
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                string? error = null;
                try { error = JObject.Parse(text).Value<string>("error"); } catch (JsonException) { }
                throw new ZkasGatewayException($"gateway answered {(int)response.StatusCode}: {error ?? "no error message"}");
            }
            try
            {
                return JObject.Parse(text);
            }
            catch (JsonException ex)
            {
                throw new ZkasGatewayException("gateway answer is not a JSON object", ex);
            }
        }
    }

    internal static ZkasChainView ParseChain(JToken? token)
    {
        if (token is not JObject chain)
            throw new ZkasGatewayException("answer has no chain view");
        return new ZkasChainView(
            RequiredUnsigned(chain, "tipDaaScore"),
            chain.Value<bool?>("walletSynced") ?? throw new ZkasGatewayException("chain view has no walletSynced"),
            (long)RequiredUnsigned(chain, "observedAt"),
            (long)RequiredUnsigned(chain, "serverTime"),
            chain.Value<string?>("lastError"));
    }

    internal static ZkasGatewayInvoice ParseInvoice(JToken token)
    {
        if (token is not JObject invoice)
            throw new ZkasGatewayException("invoice is not an object");
        var payments = (invoice["payments"] as JArray ?? throw new ZkasGatewayException("invoice has no payments (is the API key right?)"))
            .Select(p => p is JObject payment
                ? new ZkasGatewayPayment(
                    RequiredTxid(payment),
                    RequiredSompi(payment, "amountSompi"),
                    RequiredUnsigned(payment, "daaScore"))
                : throw new ZkasGatewayException("payment is not an object"))
            .ToList();
        return new ZkasGatewayInvoice(
            RequiredString(invoice, "id"),
            RequiredString(invoice, "orderId"),
            RequiredString(invoice, "address"),
            RequiredSompi(invoice, "amountSompi"),
            RequiredUnsigned(invoice, "requiredBlueScore"),
            (long)RequiredUnsigned(invoice, "expiresAt"),
            payments);
    }

    static string RequiredString(JObject o, string name) =>
        o[name] is JValue { Type: JTokenType.String } v && v.Value<string>() is { Length: > 0 } s
            ? s
            : throw new ZkasGatewayException($"missing or empty {name}");

    /// <summary>Amounts travel as decimal strings; a number here would already have lost precision.</summary>
    static ulong RequiredSompi(JObject o, string name) =>
        ulong.TryParse(RequiredString(o, name), NumberStyles.None, CultureInfo.InvariantCulture, out var v)
            ? v
            : throw new ZkasGatewayException($"{name} is not an unsigned integer string");

    /// <summary>
    /// A JSON integer that fits a u64. Fails closed: a missing or fractional score must never read
    /// as 0, because a payment at DAA 0 would look infinitely deep.
    /// </summary>
    static ulong RequiredUnsigned(JObject o, string name)
    {
        if (o[name] is JValue { Type: JTokenType.Integer } v)
        {
            try
            {
                return v.ToObject<ulong>();
            }
            catch (Exception ex) when (ex is OverflowException or JsonException or ArgumentException or InvalidCastException or FormatException)
            {
            }
        }
        throw new ZkasGatewayException($"{name} is not an unsigned integer");
    }

    static string RequiredTxid(JObject o)
    {
        var txid = RequiredString(o, "transactionId");
        if (txid.Length != 64 || !txid.All(Uri.IsHexDigit))
            throw new ZkasGatewayException("transactionId is not 32 bytes of hex");
        return txid.ToLowerInvariant();
    }
}
