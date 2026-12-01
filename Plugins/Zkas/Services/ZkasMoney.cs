using System;
using System.Globalization;

namespace BTCPayServer.Plugins.Zkas.Services;

/// <summary>ZKAS has 8 decimals; the gateway speaks integer sompi (1 ZKAS = 100,000,000 sompi).</summary>
public static class ZkasMoney
{
    public const int Divisibility = 8;
    const decimal SompiPerCoin = 100_000_000m;

    public static decimal FromSompi(ulong sompi) => sompi / SompiPerCoin;

    /// <summary>
    /// The sompi to ask for. Rounded up: an amount asked for must never be less than the amount
    /// due. Throws on negative or out-of-range input instead of wrapping.
    /// </summary>
    public static ulong ToSompiCeiling(decimal coins)
    {
        if (coins < 0)
            throw new ArgumentOutOfRangeException(nameof(coins), "amount cannot be negative");
        var sompi = decimal.Ceiling(coins * SompiPerCoin);
        if (sompi > ulong.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(coins), "amount is too large");
        return (ulong)sompi;
    }

    /// <summary>A decimal coin amount for payment links: invariant culture, no exponent, no trailing zeros.</summary>
    public static string Format(decimal coins)
    {
        var rounded = decimal.Round(coins, Divisibility, MidpointRounding.AwayFromZero);
        var text = rounded.ToString("0.########", CultureInfo.InvariantCulture);
        return text;
    }
}
