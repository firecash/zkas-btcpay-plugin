namespace BTCPayServer.Plugins.Zkas.Payments;

/// <summary>
/// The store's ZKAS settings. Changing the gateway address or key needs server-admin rights:
/// BTCPay calls the URL from its own network, so a store owner who could set it could make the
/// server reach any address it can.
/// </summary>
public class ZkasPaymentMethodConfig
{
    /// <summary>Base URL of the store's `zkas-gateway`, e.g. http://127.0.0.1:8510</summary>
    public string GatewayUrl { get; set; } = "";

    /// <summary>The gateway's merchant API key (`ZKAS_GATEWAY_API_KEY`).</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>Depth in DAA (about seconds) to settle at; null uses the store's speed policy.</summary>
    public long? SettlementDepth { get; set; }
}

/// <summary>Stored on each invoice's ZKAS prompt.</summary>
public class ZkasPromptDetails
{
    public string GatewayInvoiceId { get; set; } = "";
    public long RequiredDepth { get; set; }
}

/// <summary>Stored on each ZKAS payment.</summary>
public class ZkasPaymentData
{
    public string TransactionId { get; set; } = "";
    public string GatewayInvoiceId { get; set; } = "";
    public ulong DaaScore { get; set; }
    public long Confirmations { get; set; }
    public long RequiredDepth { get; set; }
}

public class ZkasNetwork : BTCPayNetworkBase
{
    /// <summary>Address prefixes this BTCPay instance accepts from a gateway.</summary>
    public string[] AllowedAddressPrefixes { get; set; } = [];
}
