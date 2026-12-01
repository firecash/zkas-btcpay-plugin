#nullable enable
using System.Collections.Generic;
using System.Linq;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Bitcoin;
using BTCPayServer.Plugins.Zkas.Services;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.Zkas.Payments;

/// <summary>`zkas:…?amount=1.5` — the address already carries the scheme; the wallet reads a decimal ZKAS amount.</summary>
public class ZkasPaymentLinkExtension(PaymentMethodId paymentMethodId) : IPaymentLinkExtension
{
    public PaymentMethodId PaymentMethodId { get; } = paymentMethodId;

    public string? GetPaymentLink(PaymentPrompt prompt, IUrlHelper? urlHelper)
    {
        if (string.IsNullOrEmpty(prompt.Destination))
            return null;
        var due = prompt.Calculate().Due;
        return due > 0 ? $"{prompt.Destination}?amount={ZkasMoney.Format(due)}" : prompt.Destination;
    }
}

public class ZkasCheckoutModelExtension : ICheckoutModelExtension
{
    readonly ZkasNetwork _network;
    readonly IPaymentLinkExtension _paymentLink;

    public ZkasCheckoutModelExtension(PaymentMethodId paymentMethodId, ZkasNetwork network, IEnumerable<IPaymentLinkExtension> paymentLinkExtensions)
    {
        PaymentMethodId = paymentMethodId;
        _network = network;
        _paymentLink = paymentLinkExtensions.Single(p => p.PaymentMethodId == paymentMethodId);
    }

    public PaymentMethodId PaymentMethodId { get; }
    public string Image => _network.CryptoImagePath;
    public string Badge => "";

    public void ModifyCheckoutModel(CheckoutModelContext context)
    {
        if (context is not { Handler: ZkasPaymentMethodHandler handler })
            return;
        // The same body as an on-chain coin: address, amount, QR.
        context.Model.CheckoutBodyComponentName = BitcoinCheckoutModelExtension.CheckoutBodyComponentName;
        var paid = context.InvoiceEntity.GetPayments(true)
            .Where(p => p.PaymentMethodId == PaymentMethodId)
            .Select(p => p.GetDetails<ZkasPaymentData>(handler))
            .FirstOrDefault(d => d is not null);
        if (paid is not null)
        {
            context.Model.ReceivedConfirmations = (int)System.Math.Min(paid.Confirmations, int.MaxValue);
            context.Model.RequiredConfirmations = (int)System.Math.Min(paid.RequiredDepth, int.MaxValue);
        }
        context.Model.InvoiceBitcoinUrl = _paymentLink.GetPaymentLink(context.Prompt, context.UrlHelper);
        context.Model.InvoiceBitcoinUrlQR = context.Model.InvoiceBitcoinUrl;
    }
}
