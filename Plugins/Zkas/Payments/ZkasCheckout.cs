#nullable enable
using System.Collections.Generic;
using System.Linq;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Bitcoin;
using BTCPayServer.Plugins.Zkas.Services;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.Zkas.Payments;

/// <summary>
/// `zkas:…?amount=1.5&amp;memo=Invoice%20…` — the address already carries the scheme; the wallet
/// reads a decimal ZKAS amount and offers the memo, which travels encrypted to the merchant only.
/// With the invoice id in it the merchant's wallet shows which order a payment was for, and the
/// payer's payment proof names the order.
/// </summary>
public class ZkasPaymentLinkExtension(PaymentMethodId paymentMethodId) : IPaymentLinkExtension
{
    public PaymentMethodId PaymentMethodId { get; } = paymentMethodId;

    public string? GetPaymentLink(PaymentPrompt prompt, IUrlHelper? urlHelper) =>
        string.IsNullOrEmpty(prompt.Destination) ? null : Build(prompt.Destination, prompt.Calculate().Due, prompt.ParentEntity?.Id);

    public static string Build(string destination, decimal due, string? invoiceId)
    {
        var query = new List<string>();
        if (due > 0)
            query.Add($"amount={ZkasMoney.Format(due)}");
        if (!string.IsNullOrEmpty(invoiceId))
            query.Add($"memo={System.Uri.EscapeDataString($"Invoice {invoiceId}")}");
        return query.Count == 0 ? destination : $"{destination}?{string.Join("&", query)}";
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
