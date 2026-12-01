using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zkas.Payments;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Zkas.Services;

/// <summary>
/// Polls each store's gateway for the payments of BTCPay's open ZKAS invoices and records them.
/// One request per store per poll, whatever the number of open invoices.
/// </summary>
public class ZkasListener(
    InvoiceRepository invoiceRepository,
    StoreRepository storeRepository,
    PaymentMethodHandlerDictionary handlers,
    PaymentService paymentService,
    EventAggregator eventAggregator,
    ZkasGatewayClientFactory clients,
    ZkasNetwork network,
    ILogger<ZkasListener> logger) : BackgroundService
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    /// <summary>Older than this, a gateway reading settles nothing and withdraws nothing.</summary>
    public const long MaxChainAgeSeconds = 60;
    const int QueryBatch = 200;

    readonly Dictionary<string, string> _lastStoreError = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollOnce(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "ZKAS poll failed");
            }
            try
            {
                await Task.Delay(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    public async Task PollOnce(CancellationToken cancellationToken)
    {
        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId(network.CryptoCode);
        if (!handlers.TryGetValue(pmi, out var h) || h is not ZkasPaymentMethodHandler handler)
            return;
        var monitored = await invoiceRepository.GetMonitoredInvoices(pmi, cancellationToken);
        foreach (var storeInvoices in monitored.GroupBy(i => i.StoreId))
        {
            var store = await storeRepository.FindStore(storeInvoices.Key);
            var config = store?.GetPaymentMethodConfig<ZkasPaymentMethodConfig>(pmi, handlers);
            if (!clients.TryCreate(config, out var client, out var configError))
            {
                LogStoreError(storeInvoices.Key, $"ZKAS settings unusable: {configError}");
                continue;
            }
            foreach (var batch in storeInvoices.Chunk(QueryBatch))
            {
                ZkasQueryResult result;
                try
                {
                    result = await client.Query(batch.Select(i => i.Id).ToArray(), cancellationToken);
                }
                catch (ZkasGatewayException ex)
                {
                    LogStoreError(storeInvoices.Key, ex.Message);
                    continue;
                }
                ClearStoreError(storeInvoices.Key);
                foreach (var invoice in batch)
                {
                    try
                    {
                        await Apply(invoice, handler, pmi, config!, result);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "ZKAS: could not record payments of invoice {InvoiceId}", invoice.Id);
                    }
                }
            }
        }
    }

    async Task Apply(InvoiceEntity invoice, ZkasPaymentMethodHandler handler, PaymentMethodId pmi,
        ZkasPaymentMethodConfig config, ZkasQueryResult result)
    {
        var existing = invoice.GetPayments(false).Where(p => p.PaymentMethodId == pmi).ToList();
        var snapshot = existing.Select(p => new ZkasExistingPayment(
            p.Id,
            p.Status switch
            {
                PaymentStatus.Settled => ZkasPaymentState.Settled,
                PaymentStatus.Unaccounted => ZkasPaymentState.Unaccounted,
                _ => ZkasPaymentState.Processing,
            },
            p.GetDetails<ZkasPaymentData>(handler)?.Confirmations ?? 0)).ToList();
        var decisions = ZkasReconciler.Reconcile(invoice.Id, result.Invoices, result.Chain, MaxChainAgeSeconds,
            ZkasDepthPolicy.Required(config.SettlementDepth, invoice.SpeedPolicy), snapshot);
        if (decisions.Count == 0)
            return;

        var updates = new List<PaymentEntity>();
        var added = new List<PaymentEntity>();
        foreach (var decision in decisions)
        {
            var status = decision.State switch
            {
                ZkasPaymentState.Settled => PaymentStatus.Settled,
                ZkasPaymentState.Unaccounted => PaymentStatus.Unaccounted,
                _ => PaymentStatus.Processing,
            };
            if (decision.IsNew)
            {
                var details = new ZkasPaymentData
                {
                    TransactionId = decision.TransactionId,
                    GatewayInvoiceId = decision.GatewayInvoiceId,
                    DaaScore = decision.DaaScore,
                    Confirmations = decision.Confirmations,
                    RequiredDepth = decision.RequiredDepth,
                };
                // The destination is the address that was paid, which after a re-issued prompt
                // need not be the prompt's current one.
                var blob = new PaymentBlob
                {
                    Destination = decision.Address,
                    PaymentMethodFee = 0m,
                    Divisibility = network.Divisibility,
                }.SetDetails(handler, details);
                var paymentData = new PaymentData
                {
                    Id = decision.Id,
                    InvoiceDataId = invoice.Id,
                    Created = DateTimeOffset.UtcNow,
                    Status = status,
                    Amount = ZkasMoney.FromSompi(decision.AmountSompi),
                    Currency = network.CryptoCode,
                };
                paymentData.SetBlob(pmi, blob);
                var entity = await paymentService.AddPayment(paymentData, [decision.TransactionId]);
                if (entity is not null)
                {
                    added.Add(entity);
                    logger.LogInformation("ZKAS: invoice {InvoiceId} received {Amount} ZKAS in {TxId} ({Status})",
                        invoice.Id, paymentData.Amount, decision.TransactionId, status);
                }
            }
            else
            {
                var payment = existing.Single(p => p.Id == decision.Id);
                payment.Status = status;
                if (decision.State != ZkasPaymentState.Unaccounted)
                {
                    var details = payment.GetDetails<ZkasPaymentData>(handler) ?? new ZkasPaymentData();
                    details.Confirmations = decision.Confirmations;
                    details.RequiredDepth = decision.RequiredDepth;
                    payment.Details = JToken.FromObject(details, handler.Serializer);
                }
                else
                {
                    logger.LogWarning("ZKAS: payment {PaymentId} of invoice {InvoiceId} is no longer on chain; marked unaccounted",
                        payment.Id, invoice.Id);
                }
                updates.Add(payment);
            }
        }
        await paymentService.UpdatePayments(updates);
        if (added.Count > 0)
        {
            var fresh = await invoiceRepository.GetInvoice(invoice.Id);
            foreach (var payment in added)
                eventAggregator.Publish(new InvoiceEvent(fresh, InvoiceEvent.ReceivedPayment) { Payment = payment });
        }
        eventAggregator.Publish(new InvoiceNeedUpdateEvent(invoice.Id));
    }

    void LogStoreError(string storeId, string error)
    {
        // Once per distinct error per store, not every five seconds.
        lock (_lastStoreError)
        {
            if (_lastStoreError.TryGetValue(storeId, out var last) && last == error)
                return;
            _lastStoreError[storeId] = error;
        }
        logger.LogWarning("ZKAS: store {StoreId}: {Error}", storeId, error);
    }

    void ClearStoreError(string storeId)
    {
        lock (_lastStoreError)
        {
            if (_lastStoreError.Remove(storeId))
                logger.LogInformation("ZKAS: store {StoreId}: gateway reachable again", storeId);
        }
    }
}
