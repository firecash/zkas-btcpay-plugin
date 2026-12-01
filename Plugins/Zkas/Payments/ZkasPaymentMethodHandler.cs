using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zkas.Services;
using BTCPayServer.Security;
using Microsoft.AspNetCore.Authorization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Zkas.Payments;

public class ZkasPaymentMethodHandler(ZkasNetwork network, ZkasGatewayClientFactory clients) : IPaymentMethodHandler
{
    public JsonSerializer Serializer { get; } = BlobSerializer.CreateSerializer().Serializer;
    public PaymentMethodId PaymentMethodId { get; } = PaymentTypes.CHAIN.GetPaymentMethodId(network.CryptoCode);

    public Task BeforeFetchingRates(PaymentMethodContext context)
    {
        context.Prompt.Currency = network.CryptoCode;
        context.Prompt.Divisibility = network.Divisibility;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Asks the store's gateway for a fresh address for this invoice. The gateway's answer is
    /// checked against the request before BTCPay shows the address to anyone: a payer must never
    /// be sent to an address that is malformed, for another network, or for another order.
    /// </summary>
    public async Task ConfigurePrompt(PaymentMethodContext context)
    {
        var config = ParsePaymentMethodConfig(context.PaymentMethodConfig);
        if (!clients.TryCreate(config, out var client, out var error))
            throw new PaymentMethodUnavailableException($"ZKAS is not configured: {error}");

        var invoice = context.InvoiceEntity;
        var required = ZkasDepthPolicy.Required(config.SettlementDepth, invoice.SpeedPolicy);
        // The gateway needs a positive amount. Only its own checkout page uses it; BTCPay keeps
        // the books from the payments. A top-up invoice has nothing due yet: ask for 1 sompi.
        ulong amount = 1;
        try
        {
            var due = context.Prompt.Calculate().Due;
            if (due > 0)
                amount = ZkasMoney.ToSompiCeiling(due);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
        {
            context.Logs.Write($"Could not compute the amount due ({ex.Message}); the gateway invoice carries 1 sompi",
                InvoiceEventData.EventSeverity.Warning);
        }
        var expiresIn = (long)Math.Max(60, Math.Ceiling((invoice.ExpirationTime - DateTimeOffset.UtcNow).TotalSeconds));
        var metadata = new Dictionary<string, string> { ["source"] = "btcpay", ["storeId"] = invoice.StoreId };

        ZkasGatewayInvoice created;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            created = await client.CreateInvoice(invoice.Id, amount, expiresIn, (ulong)required, metadata, timeout.Token);
        }
        catch (Exception ex) when (ex is ZkasGatewayException or OperationCanceledException)
        {
            throw new PaymentMethodUnavailableException($"the ZKAS gateway did not issue an address: {ex.Message}");
        }

        if (created.OrderId != invoice.Id || created.AmountSompi != amount || created.RequiredBlueScore != (ulong)required)
            throw new PaymentMethodUnavailableException("the ZKAS gateway answered for a different order, amount or depth");
        if (!network.AllowedAddressPrefixes.Any(prefix => ZkasAddress.IsShieldedAddress(created.Address, prefix)))
            throw new PaymentMethodUnavailableException(
                $"the ZKAS gateway returned an address that is not a shielded address for this network ({string.Join(", ", network.AllowedAddressPrefixes)})");

        context.Prompt.Destination = created.Address;
        context.Prompt.PaymentMethodFee = 0m;
        context.Prompt.Details = JObject.FromObject(new ZkasPromptDetails
        {
            GatewayInvoiceId = created.Id,
            RequiredDepth = required,
        }, Serializer);
        context.TrackedDestinations.Add(created.Address);
    }

    /// <summary>
    /// Runs when the settings are saved, from the UI or the Greenfield API. A new gateway address
    /// or key needs server-admin rights (see <see cref="ZkasPaymentMethodConfig"/>).
    /// </summary>
    public async Task ValidatePaymentMethodConfig(PaymentMethodConfigValidationContext validationContext)
    {
        ZkasPaymentMethodConfig? config;
        try
        {
            config = validationContext.Config.ToObject<ZkasPaymentMethodConfig>(Serializer);
        }
        catch (JsonException)
        {
            config = null;
        }
        if (config is null)
        {
            validationContext.ModelState.AddModelError(nameof(ZkasPaymentMethodConfig.GatewayUrl), "Invalid ZKAS configuration");
            return;
        }
        var previous = validationContext.PreviousConfig?.ToObject<ZkasPaymentMethodConfig>(Serializer);
        // An empty key keeps the one already stored, so the key never has to be shown again.
        if (string.IsNullOrWhiteSpace(config.ApiKey) && previous is not null && config.GatewayUrl == previous.GatewayUrl)
            config.ApiKey = previous.ApiKey;

        if (!ZkasGatewayClientFactory.TryParseGatewayUrl(config.GatewayUrl, out var uri, out var urlError))
            validationContext.ModelState.AddModelError(nameof(ZkasPaymentMethodConfig.GatewayUrl), urlError);
        else
            config.GatewayUrl = uri.AbsoluteUri.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(config.ApiKey))
            validationContext.ModelState.AddModelError(nameof(ZkasPaymentMethodConfig.ApiKey), "The gateway API key is required");
        else
            config.ApiKey = config.ApiKey.Trim();
        if (config.SettlementDepth is { } depth && (depth < ZkasDepthPolicy.MinimumCustom || depth > ZkasDepthPolicy.MaximumCustom))
            validationContext.ModelState.AddModelError(nameof(ZkasPaymentMethodConfig.SettlementDepth),
                $"The settlement depth must be between {ZkasDepthPolicy.MinimumCustom} and {ZkasDepthPolicy.MaximumCustom}");
        if (!validationContext.ModelState.IsValid)
            return;

        var endpointChanged = previous is null || previous.GatewayUrl != config.GatewayUrl || previous.ApiKey != config.ApiKey;
        if (endpointChanged)
        {
            var isAdmin = (await validationContext.AuthorizationService.AuthorizeAsync(validationContext.User, null,
                new PolicyRequirement(Policies.CanModifyServerSettings))).Succeeded;
            if (!isAdmin)
            {
                validationContext.SetMissingPermission(Policies.CanModifyServerSettings,
                    "Only a server admin may set the ZKAS gateway address or key: BTCPay connects to it from the server's own network.");
                return;
            }
        }
        validationContext.Config = JToken.FromObject(config, Serializer);
    }

    public ZkasPaymentMethodConfig ParsePaymentMethodConfig(JToken config) =>
        config.ToObject<ZkasPaymentMethodConfig>(Serializer) ?? throw new FormatException("Invalid ZKAS configuration");

    object IPaymentMethodHandler.ParsePaymentMethodConfig(JToken config) => ParsePaymentMethodConfig(config);

    /// <summary>The gateway's own invoice id is for the store, not for whoever views the invoice.</summary>
    public void StripDetailsForNonOwner(object details)
    {
        if (details is ZkasPromptDetails prompt)
            prompt.GatewayInvoiceId = "";
    }

    public ZkasPromptDetails ParsePaymentPromptDetails(JToken details) =>
        details.ToObject<ZkasPromptDetails>(Serializer) ?? throw new FormatException("Invalid ZKAS prompt details");

    object IPaymentMethodHandler.ParsePaymentPromptDetails(JToken details) => ParsePaymentPromptDetails(details);

    public ZkasPaymentData ParsePaymentDetails(JToken details) =>
        details.ToObject<ZkasPaymentData>(Serializer) ?? throw new FormatException("Invalid ZKAS payment details");

    object IPaymentMethodHandler.ParsePaymentDetails(JToken details) => ParsePaymentDetails(details);
}
