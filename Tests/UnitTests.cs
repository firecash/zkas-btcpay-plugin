using System.Net;
using System.Net.Http;
using System.Text;
using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.Zkas.Services;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Zkas.Tests;

public class MoneyTests
{
    [Fact]
    public void Sompi_round_trip_and_rounding_up()
    {
        Assert.Equal(150_000_000UL, ZkasMoney.ToSompiCeiling(1.5m));
        Assert.Equal(1UL, ZkasMoney.ToSompiCeiling(0.000000001m));
        Assert.Equal(1.23456789m, ZkasMoney.FromSompi(123_456_789));
        Assert.Equal(18_446_744_073_709_551_615UL, ZkasMoney.ToSompiCeiling(ZkasMoney.FromSompi(ulong.MaxValue)));
        Assert.Throws<ArgumentOutOfRangeException>(() => ZkasMoney.ToSompiCeiling(-1m));
        Assert.Throws<ArgumentOutOfRangeException>(() => ZkasMoney.ToSompiCeiling(1_000_000_000_000m));
    }

    [Fact]
    public void Format_is_invariant_and_short()
    {
        Assert.Equal("1.5", ZkasMoney.Format(1.50000000m));
        Assert.Equal("0.00000001", ZkasMoney.Format(0.00000001m));
        Assert.Equal("12", ZkasMoney.Format(12m));
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal("1.5", ZkasMoney.Format(1.5m));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }
}

public class PluginVersionTests
{
    /// <summary>The declared version must be the project's version: bump both or neither.</summary>
    [Fact]
    public void Declared_version_matches_the_assembly_version()
    {
        var plugin = new BTCPayServer.Plugins.Zkas.ZkasPlugin();
        var assembly = typeof(BTCPayServer.Plugins.Zkas.ZkasPlugin).Assembly.GetName().Version!;
        Assert.Equal(new Version(assembly.Major, assembly.Minor, assembly.Build), plugin.Version);
        Assert.Equal(3, plugin.Version.ToString().Split('.').Length);
    }
}

public class PaymentLinkTests
{
    const string Addr = "zkas:pymlrs05ey3wewv08nedheh39aj6w07fxvt2rs9dfg363gaekn4dhdmg0dhgy9saqvtf30cr8q9u2py";

    [Fact]
    public void Link_carries_decimal_amount_and_escaped_invoice_memo()
    {
        Assert.Equal($"{Addr}?amount=1.5&memo=Invoice%20AbC123", BTCPayServer.Plugins.Zkas.Payments.ZkasPaymentLinkExtension.Build(Addr, 1.5m, "AbC123"));
        // Nothing due (a top-up): no amount, still the memo.
        Assert.Equal($"{Addr}?memo=Invoice%20X", BTCPayServer.Plugins.Zkas.Payments.ZkasPaymentLinkExtension.Build(Addr, 0m, "X"));
        Assert.Equal(Addr, BTCPayServer.Plugins.Zkas.Payments.ZkasPaymentLinkExtension.Build(Addr, 0m, null));
        // A hostile id cannot add parameters.
        Assert.Equal($"{Addr}?amount=1&memo=Invoice%20a%26amount%3D9", BTCPayServer.Plugins.Zkas.Payments.ZkasPaymentLinkExtension.Build(Addr, 1m, "a&amount=9"));
    }
}

public class DepthPolicyTests
{
    [Fact]
    public void Speed_policies_and_custom_depth()
    {
        Assert.Equal(10, ZkasDepthPolicy.Required(null, SpeedPolicy.HighSpeed));
        Assert.Equal(60, ZkasDepthPolicy.Required(null, SpeedPolicy.MediumSpeed));
        Assert.Equal(300, ZkasDepthPolicy.Required(null, SpeedPolicy.LowMediumSpeed));
        Assert.Equal(600, ZkasDepthPolicy.Required(null, SpeedPolicy.LowSpeed));
        Assert.Equal(42, ZkasDepthPolicy.Required(42, SpeedPolicy.HighSpeed));
        Assert.Equal(1, ZkasDepthPolicy.Required(0, SpeedPolicy.HighSpeed));
        Assert.Equal(100_000, ZkasDepthPolicy.Required(10_000_000, SpeedPolicy.HighSpeed));
    }
}

public class GatewayUrlTests
{
    [Theory]
    [InlineData("http://127.0.0.1:8510", true)]
    [InlineData("https://pay.example.com/base", true)]
    [InlineData("ftp://127.0.0.1", false)]
    [InlineData("127.0.0.1:8510", false)]
    [InlineData("http://user:pw@127.0.0.1:8510", false)]
    [InlineData("http://127.0.0.1:8510/?x=1", false)]
    [InlineData("", false)]
    public void Only_plain_http_urls_are_accepted(string url, bool ok)
    {
        Assert.Equal(ok, ZkasGatewayClientFactory.TryParseGatewayUrl(url, out _, out _));
    }
}

public class ConfigValidatorTests
{
    static BTCPayServer.Plugins.Zkas.Payments.ZkasPaymentMethodConfig Cfg(string url, string key, long? depth = null) =>
        new() { GatewayUrl = url, ApiKey = key, SettlementDepth = depth };

    [Theory]
    [InlineData("http://127.0.0.1:8510", true)]
    [InlineData("http://localhost:8510", true)]
    [InlineData("http://zkas-gateway:8510", true)]          // Docker service name
    [InlineData("http://10.0.0.5:8510", true)]
    [InlineData("http://172.17.0.1:8510", true)]            // Docker bridge
    [InlineData("http://192.168.1.10:8510", true)]
    [InlineData("http://[::1]:8510", true)]
    [InlineData("http://[fd00::5]:8510", true)]
    [InlineData("http://pay.example.com", false)]           // plaintext key over the internet
    [InlineData("http://8.8.8.8:8510", false)]
    [InlineData("http://172.32.0.1:8510", false)]           // just outside 172.16/12
    [InlineData("https://pay.example.com", true)]
    [InlineData("https://pay.example.com/base/", true)]
    public void Plain_http_only_for_hosts_that_cannot_be_public(string url, bool ok)
    {
        Assert.Equal(ok, ZkasConfigValidator.TryNormaliseUrl(url, out _, out _));
    }

    [Fact]
    public void A_blank_key_keeps_the_stored_one_only_for_the_same_gateway()
    {
        var stored = Cfg("http://127.0.0.1:8510", "secret");
        // Same gateway written with a trailing slash and spaces: still the same gateway.
        var same = ZkasConfigValidator.Validate(Cfg(" http://127.0.0.1:8510/ ", ""), stored);
        Assert.True(same.IsValid);
        Assert.Equal("secret", same.Config.ApiKey);
        Assert.False(ZkasConfigValidator.EndpointChanged(same.Config, stored));
        // Another gateway: the stored key is not carried over to it.
        var moved = ZkasConfigValidator.Validate(Cfg("http://127.0.0.1:9999", ""), stored);
        Assert.False(moved.IsValid);
        Assert.Contains(moved.Errors, e => e.Field == "ApiKey");
    }

    [Fact]
    public void Url_and_depth_are_normalised_or_refused()
    {
        var ok = ZkasConfigValidator.Validate(Cfg("https://pay.example.com/base/", "k", 60), null);
        Assert.True(ok.IsValid);
        Assert.Equal("https://pay.example.com/base", ok.Config.GatewayUrl);
        Assert.True(ZkasConfigValidator.EndpointChanged(ok.Config, null));
        Assert.False(ZkasConfigValidator.Validate(Cfg("https://pay.example.com", "k", 0), null).IsValid);
        Assert.False(ZkasConfigValidator.Validate(Cfg("https://pay.example.com", "k", 100_001), null).IsValid);
        Assert.False(ZkasConfigValidator.Validate(Cfg("ftp://x", "k"), null).IsValid);
    }
}

public class RateProviderTests
{
    [Fact]
    public void A_sane_ticker_is_a_rate_and_a_broken_one_is_not()
    {
        var good = NonKycRateProvider.ParseTicker("""{"ticker_id":"ZKAS_USDT","bid":"0.0028085","ask":"0.0028201"}""", "ZKAS_USDT");
        Assert.NotNull(good);
        Assert.Equal("ZKAS", good!.CurrencyPair.Left);
        Assert.Equal("USDT", good.CurrencyPair.Right);
        Assert.Equal(0.0028085m, good.BidAsk.Bid);
        Assert.Equal(0.0028201m, good.BidAsk.Ask);

        Assert.Null(NonKycRateProvider.ParseTicker("{}", "ZKAS_USDT"));
        Assert.Null(NonKycRateProvider.ParseTicker("""{"ticker_id":"BTC_USDT","bid":"1","ask":"2"}""", "ZKAS_USDT"));
        Assert.Null(NonKycRateProvider.ParseTicker("""{"ticker_id":"ZKAS_USDT","bid":"0","ask":"2"}""", "ZKAS_USDT"));
        Assert.Null(NonKycRateProvider.ParseTicker("""{"ticker_id":"ZKAS_USDT","bid":"3","ask":"2"}""", "ZKAS_USDT"));
        Assert.Null(NonKycRateProvider.ParseTicker("""{"ticker_id":"ZKAS_USDT","bid":"-1","ask":"2"}""", "ZKAS_USDT"));
        Assert.Null(NonKycRateProvider.ParseTicker("not json", "ZKAS_USDT"));
        // A hollow book: 50% between the best bid and ask.
        Assert.Null(NonKycRateProvider.ParseTicker("""{"ticker_id":"ZKAS_USDT","bid":"0.002","ask":"0.003"}""", "ZKAS_USDT"));
        Assert.NotNull(NonKycRateProvider.ParseTicker("""{"ticker_id":"ZKAS_USDT","bid":"0.0025","ask":"0.003"}""", "ZKAS_USDT"));
    }
}

public class GatewayClientTests
{
    const string Txid = "ab00000000000000000000000000000000000000000000000000000000000000";

    static JObject InvoiceJson() => JObject.Parse($$"""
        {"id":"inv_1","orderId":"o1","address":"zkasdev:q","amountSompi":"9007199254740993","paidSompi":"0",
         "status":"new","createdAt":1,"expiresAt":900,"requiredBlueScore":60,"diversifierIndex":3,
         "payments":[{"transactionId":"{{Txid}}","amountSompi":"9007199254740993","daaScore":500}]}
        """);

    [Fact]
    public void A_full_invoice_parses_exactly()
    {
        var invoice = ZkasGatewayClient.ParseInvoice(InvoiceJson());
        Assert.Equal(9_007_199_254_740_993UL, invoice.AmountSompi);
        Assert.Equal(60UL, invoice.RequiredBlueScore);
        var payment = Assert.Single(invoice.Payments);
        Assert.Equal(Txid, payment.TransactionId);
        Assert.Equal(9_007_199_254_740_993UL, payment.AmountSompi);
        Assert.Equal(500UL, payment.DaaScore);
    }

    [Theory]
    [InlineData("payments", null)]                       // public view: no payments, so the key is wrong
    [InlineData("amountSompi", 5)]                       // a number, not a string
    [InlineData("requiredBlueScore", "60")]              // a string, not a number
    [InlineData("address", "")]
    public void A_malformed_invoice_is_refused(string field, object? value)
    {
        var json = InvoiceJson();
        if (value is null) json.Remove(field); else json[field] = JToken.FromObject(value);
        Assert.Throws<ZkasGatewayException>(() => ZkasGatewayClient.ParseInvoice(json));
    }

    [Theory]
    [InlineData("daaScore", null)]
    [InlineData("daaScore", -1)]
    [InlineData("daaScore", 1.5)]
    [InlineData("transactionId", "xyz")]
    [InlineData("amountSompi", "-5")]
    public void A_malformed_payment_is_refused(string field, object? value)
    {
        var json = InvoiceJson();
        var payment = (JObject)json["payments"]![0]!;
        if (value is null) payment.Remove(field); else payment[field] = JToken.FromObject(value);
        Assert.Throws<ZkasGatewayException>(() => ZkasGatewayClient.ParseInvoice(json));
    }

    [Fact]
    public void A_chain_view_without_a_time_is_refused()
    {
        Assert.Throws<ZkasGatewayException>(() => ZkasGatewayClient.ParseChain(JObject.Parse("""{"tipDaaScore":5,"walletSynced":true,"observedAt":1}""")));
        var chain = ZkasGatewayClient.ParseChain(JObject.Parse("""{"tipDaaScore":5,"walletSynced":true,"observedAt":100,"serverTime":130,"lastError":null}"""));
        Assert.Equal(30, chain.AgeSeconds);
    }

    sealed class Fake(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Last;
        public string? LastBody;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task Create_sends_the_key_and_amount_as_a_string()
    {
        var fake = new Fake(HttpStatusCode.OK, InvoiceJson().ToString());
        var client = new ZkasGatewayClient(new HttpClient(fake), new Uri("http://gw.local:8510/base"), "secret-key");
        await client.CreateInvoice("o1", 9_007_199_254_740_993, 900, 60, new Dictionary<string, string> { ["source"] = "btcpay" }, default);
        Assert.Equal("http://gw.local:8510/base/api/v1/invoices", fake.Last!.RequestUri!.ToString());
        Assert.Equal("Bearer", fake.Last.Headers.Authorization!.Scheme);
        Assert.Equal("secret-key", fake.Last.Headers.Authorization.Parameter);
        var sent = JObject.Parse(fake.LastBody!);
        Assert.Equal(JTokenType.String, sent["amountSompi"]!.Type);
        Assert.Equal("9007199254740993", sent.Value<string>("amountSompi"));
        Assert.Equal(60, sent.Value<long>("requiredBlueScore"));
    }

    [Fact]
    public async Task An_error_answer_becomes_a_gateway_exception_with_the_message()
    {
        var client = new ZkasGatewayClient(new HttpClient(new Fake(HttpStatusCode.Unauthorized, """{"error":"invalid API key"}""")), new Uri("http://gw.local"), "k");
        var ex = await Assert.ThrowsAsync<ZkasGatewayException>(() => client.Query(["o1"], default));
        Assert.Contains("401", ex.Message);
        Assert.Contains("invalid API key", ex.Message);
    }
}
