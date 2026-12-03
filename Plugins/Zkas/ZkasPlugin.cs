using System;
using System.Globalization;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Hosting;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zkas.Payments;
using BTCPayServer.Plugins.Zkas.Services;
using BTCPayServer.Services;
using Microsoft.Extensions.DependencyInjection;
using NBitcoin;
using NBXplorer;

namespace BTCPayServer.Plugins.Zkas;

public class ZkasPlugin : BaseBTCPayServerPlugin
{
    public const string CryptoCode = "ZKAS";

    // Declared, not read from the assembly: built inside a git checkout the informational version
    // carries "+<commit>", BTCPay cannot parse that and falls back to the four-part assembly
    // version, so the same release would report 0.1.0 or 0.1.0.0 depending on where it was built.
    public override Version Version => new(0, 1, 1);

    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    [
        new() { Identifier = nameof(BTCPayServer), Condition = ">=2.4.7" }
    ];

    public override void Execute(IServiceCollection services)
    {
        var pluginServices = (PluginServiceCollection)services;
        var chainName = pluginServices.BootstrapServices.GetRequiredService<NBXplorerNetworkProvider>().NetworkType;
        var mainnet = chainName == ChainName.Mainnet;

        var network = new ZkasNetwork
        {
            CryptoCode = CryptoCode,
            DisplayName = "ZKas",
            Divisibility = ZkasMoney.Divisibility,
            CryptoImagePath = "zkas.png",
            DefaultRateRules =
            [
                "ZKAS_X = ZKAS_BTC * BTC_X",
                "ZKAS_BTC = zkasnonkyc(ZKAS_USDT) / zkasnonkyc(BTC_USDT)",
            ],
            // A mainnet BTCPay must never show a test-network address, and the other way round.
            AllowedAddressPrefixes = mainnet
                ? [ZkasAddress.NetworkPrefixes["mainnet"]]
                : [ZkasAddress.NetworkPrefixes["testnet"], ZkasAddress.NetworkPrefixes["simnet"], ZkasAddress.NetworkPrefixes["devnet"]],
        };
        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId(CryptoCode);
        services.AddDefaultPrettyName(pmi, network.DisplayName);
        services.AddBTCPayNetwork(network)
            .AddTransactionLinkProvider(pmi, new ZkasTransactionLinkProvider(mainnet ? "https://explorer.zkas.info/transactions/{0}" : ""));
        services.AddSingleton(network);

        services.AddHttpClient(ZkasGatewayClientFactory.HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(15);
                // A gateway answer is a few KB per invoice; anything near this is a fault.
                client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
            })
            // Never follow a redirect: the admin chose one address, and a redirect could point the
            // server (and its API key) somewhere else.
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<ZkasGatewayClientFactory>();
        services.AddSingleton(provider =>
            (IPaymentMethodHandler)ActivatorUtilities.CreateInstance(provider, typeof(ZkasPaymentMethodHandler), network));
        services.AddSingleton(provider =>
            (IPaymentLinkExtension)ActivatorUtilities.CreateInstance(provider, typeof(ZkasPaymentLinkExtension), pmi));
        services.AddSingleton(provider =>
            (ICheckoutModelExtension)ActivatorUtilities.CreateInstance(provider, typeof(ZkasCheckoutModelExtension), pmi, network));
        services.AddSingleton<ZkasListener>();
        services.AddHostedService(provider => provider.GetRequiredService<ZkasListener>());
        services.AddRateProvider<NonKycRateProvider>();

        services.AddUIExtension("store-wallets-nav", "/Views/Zkas/StoreWalletsNavZkasExtension.cshtml");
        services.AddUIExtension("store-invoices-payments", "/Views/Zkas/ViewZkasPaymentData.cshtml");
    }

    class ZkasTransactionLinkProvider(string blockExplorerLink) : DefaultTransactionLinkProvider(blockExplorerLink)
    {
        public override string? GetTransactionLink(string paymentId)
        {
            if (string.IsNullOrEmpty(BlockExplorerLink))
                return null;
            // Payment ids are `txid#address`; the explorer wants the txid.
            var txid = paymentId.Split('#')[0];
            return string.Format(CultureInfo.InvariantCulture, BlockExplorerLink, txid);
        }
    }
}
