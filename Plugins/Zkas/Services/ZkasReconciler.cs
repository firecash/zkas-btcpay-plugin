using System;
using System.Collections.Generic;
using System.Linq;

namespace BTCPayServer.Plugins.Zkas.Services;

public enum ZkasPaymentState
{
    Processing,
    Settled,
    Unaccounted,
}

/// <summary>A payment BTCPay already holds for one invoice.</summary>
public record ZkasExistingPayment(string Id, ZkasPaymentState State, long Confirmations);

/// <summary>A change to make to BTCPay's payments for one invoice.</summary>
public record ZkasPaymentDecision(
    string Id,
    bool IsNew,
    ZkasPaymentState State,
    string TransactionId,
    string Address,
    string GatewayInvoiceId,
    ulong AmountSompi,
    ulong DaaScore,
    long Confirmations,
    long RequiredDepth);

/// <summary>
/// Decides, from one gateway reading, what BTCPay's payments for one invoice should be. Pure, so
/// every rule below is unit-tested without a database.
///
/// Rules:
/// * A payment is settled only on a fresh reading (wallet synced, poll recent) and once its depth
///   reaches the larger of the store's policy and the depth the gateway invoice was created with.
/// * A settled payment is never moved back. The gateway withdraws only payments shallower than
///   that same depth, so a settled payment is never one the chain can still take away.
/// * A processing payment the gateway no longer lists is marked unaccounted, but only on a fresh
///   reading: a gateway that is restarting or rescanning answers with gaps, not reversals.
/// * Payments are only ever taken from gateway invoices whose order id is this BTCPay invoice.
/// </summary>
public static class ZkasReconciler
{
    public static string PaymentId(string transactionId, string address) => $"{transactionId}#{address}";

    public static IReadOnlyList<ZkasPaymentDecision> Reconcile(
        string btcpayInvoiceId,
        IEnumerable<ZkasGatewayInvoice> gatewayInvoices,
        ZkasChainView chain,
        long maxChainAgeSeconds,
        long policyDepth,
        IReadOnlyCollection<ZkasExistingPayment> existing)
    {
        var fresh = chain.IsFresh(maxChainAgeSeconds);
        var byId = existing.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var decisions = new List<ZkasPaymentDecision>();

        foreach (var invoice in gatewayInvoices.Where(i => i.OrderId == btcpayInvoiceId))
        {
            var required = Math.Max(policyDepth, (long)Math.Min(invoice.RequiredBlueScore, (ulong)long.MaxValue));
            foreach (var payment in invoice.Payments)
            {
                if (payment.AmountSompi == 0)
                    continue;
                var id = PaymentId(payment.TransactionId, invoice.Address);
                if (!seen.Add(id))
                    continue;
                var depth = chain.TipDaaScore > payment.DaaScore ? (long)Math.Min(chain.TipDaaScore - payment.DaaScore, (ulong)long.MaxValue) : 0;
                // Stored depth stops at the requirement: past it nothing changes, and BTCPay need
                // not rewrite the payment on every poll.
                var confirmations = Math.Min(depth, required);
                var deepEnough = fresh && depth >= required;
                byId.TryGetValue(id, out var current);
                ZkasPaymentState state = current?.State switch
                {
                    ZkasPaymentState.Settled => ZkasPaymentState.Settled,
                    _ => deepEnough ? ZkasPaymentState.Settled : ZkasPaymentState.Processing,
                };
                if (current is not null && current.State == state && current.Confirmations == confirmations)
                    continue;
                decisions.Add(new ZkasPaymentDecision(id, current is null, state, payment.TransactionId, invoice.Address,
                    invoice.Id, payment.AmountSompi, payment.DaaScore, confirmations, required));
            }
        }

        if (fresh)
        {
            foreach (var payment in existing)
            {
                if (payment.State != ZkasPaymentState.Processing || seen.Contains(payment.Id))
                    continue;
                decisions.Add(new ZkasPaymentDecision(payment.Id, false, ZkasPaymentState.Unaccounted, "", "", "", 0, 0,
                    payment.Confirmations, 0));
            }
        }
        return decisions;
    }
}
