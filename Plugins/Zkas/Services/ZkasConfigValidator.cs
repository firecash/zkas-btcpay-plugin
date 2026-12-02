using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using BTCPayServer.Plugins.Zkas.Payments;

namespace BTCPayServer.Plugins.Zkas.Services;

/// <summary>
/// One set of rules for the store's ZKAS settings, used by the settings page and by the
/// Greenfield API alike, so neither path can accept what the other refuses.
/// </summary>
public static class ZkasConfigValidator
{
    public record Result(ZkasPaymentMethodConfig Config, IReadOnlyList<(string Field, string Error)> Errors)
    {
        public bool IsValid => Errors.Count == 0;
    }

    /// <summary>
    /// Normalises <paramref name="input"/> and checks it. A blank API key keeps the stored one, but
    /// only for the same gateway URL: a stored key is never sent to an address it was not entered for.
    /// </summary>
    public static Result Validate(ZkasPaymentMethodConfig input, ZkasPaymentMethodConfig? previous)
    {
        var errors = new List<(string, string)>();
        var config = new ZkasPaymentMethodConfig
        {
            GatewayUrl = input.GatewayUrl?.Trim() ?? "",
            ApiKey = input.ApiKey?.Trim() ?? "",
            SettlementDepth = input.SettlementDepth,
        };
        if (TryNormaliseUrl(config.GatewayUrl, out var normalised, out var urlError))
            config.GatewayUrl = normalised;
        else
            errors.Add((nameof(ZkasPaymentMethodConfig.GatewayUrl), urlError));

        if (config.ApiKey.Length == 0 && previous is not null && previous.GatewayUrl == config.GatewayUrl)
            config.ApiKey = previous.ApiKey;
        if (config.ApiKey.Length == 0)
            errors.Add((nameof(ZkasPaymentMethodConfig.ApiKey), "The gateway API key is required"));

        if (config.SettlementDepth is { } depth && (depth < ZkasDepthPolicy.MinimumCustom || depth > ZkasDepthPolicy.MaximumCustom))
            errors.Add((nameof(ZkasPaymentMethodConfig.SettlementDepth),
                $"The settlement depth must be between {ZkasDepthPolicy.MinimumCustom} and {ZkasDepthPolicy.MaximumCustom}"));
        return new Result(config, errors);
    }

    /// <summary>True when the gateway address or key differs from what is stored (server-admin only).</summary>
    public static bool EndpointChanged(ZkasPaymentMethodConfig config, ZkasPaymentMethodConfig? previous) =>
        previous is null || previous.GatewayUrl != config.GatewayUrl || previous.ApiKey != config.ApiKey;

    /// <summary>
    /// An absolute http(s) URL without credentials, query or fragment, with the trailing slash
    /// removed. Plain http is accepted only for a host that cannot be on the public internet
    /// (loopback, private and link-local addresses, `localhost`, single-label names such as a
    /// Docker service): anywhere else the API key would cross the network in the clear.
    /// </summary>
    public static bool TryNormaliseUrl(string? text, out string normalised, out string error)
    {
        normalised = "";
        if (!ZkasGatewayClientFactory.TryParseGatewayUrl(text, out var uri, out var parseError))
        {
            error = parseError;
            return false;
        }
        if (uri.Scheme == Uri.UriSchemeHttp && !IsLocalHost(uri))
        {
            error = "use https for a gateway that is not on this machine or a private network";
            return false;
        }
        normalised = uri.AbsoluteUri.TrimEnd('/');
        error = "";
        return true;
    }

    public static bool IsLocalHost(Uri uri)
    {
        if (uri.HostNameType is UriHostNameType.Dns)
        {
            var host = uri.IdnHost;
            return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || !host.Contains('.');
        }
        if (!IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var ip))
            return false;
        if (IPAddress.IsLoopback(ip))
            return true;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254);
        }
        // fc00::/7 unique local, fe80::/10 link local.
        return ip.IsIPv6UniqueLocal || ip.IsIPv6LinkLocal;
    }
}
