using System;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http;
using BTCPayServer.Plugins.Zkas.Payments;

namespace BTCPayServer.Plugins.Zkas.Services;

public class ZkasGatewayClientFactory(IHttpClientFactory httpClientFactory)
{
    public const string HttpClientName = "ZKAS_GATEWAY";

    /// <summary>Checks a store's settings and makes a client, or says what is wrong.</summary>
    public bool TryCreate(ZkasPaymentMethodConfig? config, [NotNullWhen(true)] out ZkasGatewayClient? client, [NotNullWhen(false)] out string? error)
    {
        client = null;
        if (!TryParseGatewayUrl(config?.GatewayUrl, out var uri, out error))
            return false;
        if (string.IsNullOrWhiteSpace(config!.ApiKey))
        {
            error = "the gateway API key is not set";
            return false;
        }
        client = new ZkasGatewayClient(httpClientFactory.CreateClient(HttpClientName), uri, config.ApiKey);
        return true;
    }

    /// <summary>An absolute http(s) URL without credentials, query or fragment.</summary>
    public static bool TryParseGatewayUrl(string? text, [NotNullWhen(true)] out Uri? uri, [NotNullWhen(false)] out string? error)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(text) || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var parsed))
        {
            error = "the gateway URL is not an absolute URL";
            return false;
        }
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
        {
            error = "the gateway URL must be http or https";
            return false;
        }
        if (!string.IsNullOrEmpty(parsed.UserInfo) || !string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment))
        {
            error = "the gateway URL must not carry credentials, a query or a fragment";
            return false;
        }
        uri = parsed;
        error = null;
        return true;
    }
}
