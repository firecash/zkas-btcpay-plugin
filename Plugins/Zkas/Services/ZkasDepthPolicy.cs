using System;
using BTCPayServer.Client.Models;

namespace BTCPayServer.Plugins.Zkas.Services;

/// <summary>
/// How deep a payment must be, in DAA score (about one per second on ZKas), before BTCPay counts
/// it as settled.
///
/// The gateway only reports payments from the wallet's settled history, which trails the chain
/// tip by roughly 200 DAA, so a payment is already deep when BTCPay first sees it. The policy
/// below is the merchant's floor on top of that. It is also sent to the gateway as the invoice's
/// required depth, which is the depth below which the gateway may still withdraw a payment the
/// chain no longer shows: settling at exactly that depth means nothing BTCPay settles can be
/// withdrawn afterwards.
/// </summary>
public static class ZkasDepthPolicy
{
    public const long HighSpeed = 10;
    public const long MediumSpeed = 60;
    public const long LowMediumSpeed = 300;
    public const long LowSpeed = 600;

    public const long MinimumCustom = 1;
    public const long MaximumCustom = 100_000;

    public static long Required(long? customDepth, SpeedPolicy speedPolicy)
    {
        if (customDepth is { } custom)
            return Math.Clamp(custom, MinimumCustom, MaximumCustom);
        return speedPolicy switch
        {
            SpeedPolicy.HighSpeed => HighSpeed,
            SpeedPolicy.MediumSpeed => MediumSpeed,
            SpeedPolicy.LowMediumSpeed => LowMediumSpeed,
            SpeedPolicy.LowSpeed => LowSpeed,
            _ => LowSpeed,
        };
    }
}
