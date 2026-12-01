using System;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zkas.Payments;
using BTCPayServer.Plugins.Zkas.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.Zkas.Controllers;

/// <summary>
/// The store's ZKAS page. Server admins only, like the Monero plugin: the gateway URL is called
/// from the server, so only someone who already controls the server may choose it.
/// </summary>
[Route("stores/{storeId}/zkas")]
[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[Authorize(Policy = Policies.CanModifyServerSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
public class UIZkasStoreController(
    StoreRepository storeRepository,
    PaymentMethodHandlerDictionary handlers,
    ZkasGatewayClientFactory clients,
    ZkasNetwork network) : Controller
{
    const string ViewPath = "/Views/Zkas/GetStoreZkasPaymentMethod.cshtml";

    StoreData StoreData => HttpContext.GetStoreData();
    PaymentMethodId Pmi => PaymentTypes.CHAIN.GetPaymentMethodId(network.CryptoCode);

    [HttpGet("")]
    public async Task<IActionResult> GetStoreZkasPaymentMethod()
    {
        var vm = Load(StoreData);
        await Probe(vm, Current(StoreData));
        return View(ViewPath, vm);
    }

    [HttpPost("")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> GetStoreZkasPaymentMethod(ZkasSettingsViewModel vm, string command)
    {
        var store = StoreData;
        var previous = Current(store);
        var config = new ZkasPaymentMethodConfig
        {
            GatewayUrl = vm.GatewayUrl?.Trim() ?? "",
            // Left blank, the stored key stays, but only for the same gateway: a key is never
            // sent to a different address than the one it was entered for.
            ApiKey = string.IsNullOrWhiteSpace(vm.ApiKey) && previous?.GatewayUrl == vm.GatewayUrl?.Trim().TrimEnd('/')
                ? previous?.ApiKey ?? ""
                : vm.ApiKey?.Trim() ?? "",
            SettlementDepth = vm.UseCustomDepth ? vm.CustomDepth : null,
        };
        if (!ZkasGatewayClientFactory.TryParseGatewayUrl(config.GatewayUrl, out var uri, out var urlError))
            ModelState.AddModelError(nameof(vm.GatewayUrl), urlError);
        else
            config.GatewayUrl = uri.AbsoluteUri.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(config.ApiKey))
            ModelState.AddModelError(nameof(vm.ApiKey), "The gateway API key is required");
        if (vm.UseCustomDepth && vm.CustomDepth is null)
            ModelState.AddModelError(nameof(vm.CustomDepth), "Set the depth, or use the store's speed policy");

        if (ModelState.IsValid)
        {
            await Probe(vm, config);
            if (vm.GatewayNetwork is { } gatewayNetwork &&
                !network.AllowedAddressPrefixes.Contains(ZkasAddress.NetworkPrefixes.GetValueOrDefault(gatewayNetwork, "")))
            {
                ModelState.AddModelError(nameof(vm.GatewayUrl),
                    $"That gateway runs on {gatewayNetwork}; this BTCPay Server accepts only {string.Join(", ", network.AllowedAddressPrefixes)} addresses.");
            }
        }
        if (!ModelState.IsValid || command == "test")
        {
            vm.ApiKey = null;
            vm.HasApiKey = !string.IsNullOrEmpty(previous?.ApiKey);
            return View(ViewPath, vm);
        }

        var blob = store.GetStoreBlob();
        store.SetPaymentMethodConfig(handlers[Pmi], config);
        blob.SetExcluded(Pmi, !vm.Enabled);
        store.SetStoreBlob(blob);
        await storeRepository.UpdateStore(store);
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = vm.GatewayError is null ? StatusMessageModel.StatusSeverity.Success : StatusMessageModel.StatusSeverity.Warning,
            Message = vm.GatewayError is null
                ? "ZKAS settings saved."
                : $"ZKAS settings saved, but the gateway did not answer: {vm.GatewayError}",
        });
        return RedirectToAction(nameof(GetStoreZkasPaymentMethod), new { storeId = store.Id });
    }

    ZkasPaymentMethodConfig? Current(StoreData store) =>
        store.GetPaymentMethodConfig<ZkasPaymentMethodConfig>(Pmi, handlers);

    ZkasSettingsViewModel Load(StoreData store)
    {
        var config = Current(store);
        return new ZkasSettingsViewModel
        {
            Enabled = config is not null && !store.GetStoreBlob().GetExcludedPaymentMethods().Match(Pmi),
            GatewayUrl = config?.GatewayUrl,
            HasApiKey = !string.IsNullOrEmpty(config?.ApiKey),
            UseCustomDepth = config?.SettlementDepth is not null,
            CustomDepth = config?.SettlementDepth,
        };
    }

    /// <summary>Asks the gateway for its network and chain view, for display.</summary>
    async Task Probe(ZkasSettingsViewModel vm, ZkasPaymentMethodConfig? config)
    {
        if (config is null || !clients.TryCreate(config, out var client, out var error))
            return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var (gatewayNetwork, chain) = await client.Status(timeout.Token);
            vm.GatewayNetwork = gatewayNetwork;
            vm.TipDaaScore = chain.TipDaaScore;
            vm.WalletSynced = chain.WalletSynced;
            vm.ChainAgeSeconds = chain.AgeSeconds == long.MaxValue ? null : chain.AgeSeconds;
            vm.GatewayError = chain.LastError;
        }
        catch (Exception ex) when (ex is ZkasGatewayException or OperationCanceledException)
        {
            vm.GatewayError = ex.Message;
        }
    }
}

public class ZkasSettingsViewModel
{
    public bool Enabled { get; set; }

    [Display(Name = "Gateway URL")]
    public string? GatewayUrl { get; set; }

    [Display(Name = "Gateway API key")]
    public string? ApiKey { get; set; }

    public bool HasApiKey { get; set; }

    [Display(Name = "Use a custom settlement depth")]
    public bool UseCustomDepth { get; set; }

    [Display(Name = "Settlement depth (DAA, about seconds)")]
    [Range(ZkasDepthPolicy.MinimumCustom, ZkasDepthPolicy.MaximumCustom)]
    public long? CustomDepth { get; set; }

    public string? GatewayNetwork { get; set; }
    public ulong? TipDaaScore { get; set; }
    public bool? WalletSynced { get; set; }
    public long? ChainAgeSeconds { get; set; }
    public string? GatewayError { get; set; }
}
