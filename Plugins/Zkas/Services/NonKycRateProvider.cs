using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Rating;
using BTCPayServer.Services.Rates;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Zkas.Services;

/// <summary>
/// ZKAS/USDT and BTC/USDT best bid and ask from NonKYC's public ticker, so BTCPay can price ZKAS:
/// `ZKAS_BTC = zkasnonkyc(ZKAS_USDT) / zkasnonkyc(BTC_USDT)`, then BTC to the store currency as usual.
/// </summary>
public class NonKycRateProvider(IHttpClientFactory httpClientFactory) : IRateProvider
{
    // Not plain "nonkyc": BTCPay adds providers with Dictionary.Add, so if BTCPay ever ships its own
    // "nonkyc" a same-named plugin provider would stop BTCPay from starting.
    public const string Id = "zkasnonkyc";
    const string TickerUrl = "https://api.nonkyc.io/api/v2/ticker/";
    static readonly string[] Pairs = ["ZKAS_USDT", "BTC_USDT"];

    public RateSourceInfo RateSourceInfo => new(Id, "NonKYC (ZKas plugin)", TickerUrl + "ZKAS_USDT");

    public async Task<PairRate[]> GetRatesAsync(CancellationToken cancellationToken)
    {
        var http = httpClientFactory.CreateClient("EXCHANGE_NONKYC");
        var rates = new List<PairRate>();
        foreach (var pair in Pairs)
        {
            var text = await http.GetStringAsync(TickerUrl + pair, cancellationToken);
            if (ParseTicker(text, pair) is { } rate)
                rates.Add(rate);
        }
        return rates.ToArray();
    }

    /// <summary>Widest bid/ask gap, relative to the bid, that still counts as a price.</summary>
    public const decimal MaxSpread = 0.20m;

    /// <summary>
    /// A rate only from a sane two-sided book: both sides positive, the ask not below the bid, and
    /// the two within <see cref="MaxSpread"/>. A one-sided, crossed or hollow book is no price at
    /// all: BTCPay then refuses ZKAS for that invoice rather than price goods off a stale order.
    /// </summary>
    public static PairRate? ParseTicker(string json, string pair)
    {
        JObject ticker;
        try
        {
            ticker = JObject.Parse(json);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return null;
        }
        if (ticker.Value<string>("ticker_id") != pair)
            return null;
        if (!TryDecimal(ticker, "bid", out var bid) || !TryDecimal(ticker, "ask", out var ask))
            return null;
        if (bid <= 0 || ask <= 0 || ask < bid)
            return null;
        if ((ask - bid) / bid > MaxSpread)
            return null;
        var parts = pair.Split('_');
        return new PairRate(new CurrencyPair(parts[0], parts[1]), new BidAsk(bid, ask));
    }

    static bool TryDecimal(JObject o, string name, out decimal value) =>
        decimal.TryParse(o.Value<string>(name), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
}
