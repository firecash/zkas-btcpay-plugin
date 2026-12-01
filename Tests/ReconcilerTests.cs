using BTCPayServer.Plugins.Zkas.Services;
using Xunit;

namespace BTCPayServer.Plugins.Zkas.Tests;

public class ReconcilerTests
{
    const string Order = "btcpay-invoice-1";
    const string Address = "zkasdev:qaddr";
    const string Tx = "aa00000000000000000000000000000000000000000000000000000000000000";
    const string Tx2 = "bb00000000000000000000000000000000000000000000000000000000000000";

    static ZkasChainView Fresh(ulong tip) => new(tip, true, 1_000, 1_010, null);
    static ZkasChainView Stale(ulong tip) => new(tip, true, 1_000, 2_000, null);
    static ZkasChainView Unsynced(ulong tip) => new(tip, false, 1_000, 1_005, null);

    static ZkasGatewayInvoice Invoice(ulong required, params ZkasGatewayPayment[] payments) =>
        new("inv_1", Order, Address, 100_000_000, required, 2_000, payments);

    static IReadOnlyList<ZkasPaymentDecision> Run(ZkasChainView chain, long policy, IEnumerable<ZkasGatewayInvoice> invoices,
        params ZkasExistingPayment[] existing) =>
        ZkasReconciler.Reconcile(Order, invoices, chain, 60, policy, existing);

    [Fact]
    public void A_new_shallow_payment_is_added_as_processing()
    {
        var d = Run(Fresh(1_030), 60, [Invoice(60, new ZkasGatewayPayment(Tx, 100_000_000, 1_000))]);
        var only = Assert.Single(d);
        Assert.True(only.IsNew);
        Assert.Equal(ZkasPaymentState.Processing, only.State);
        Assert.Equal(30, only.Confirmations);
        Assert.Equal(ZkasReconciler.PaymentId(Tx, Address), only.Id);
        Assert.Equal(100_000_000UL, only.AmountSompi);
    }

    [Fact]
    public void A_payment_settles_once_deep_enough_on_a_fresh_reading()
    {
        var d = Run(Fresh(1_060), 60, [Invoice(60, new ZkasGatewayPayment(Tx, 5, 1_000))]);
        Assert.Equal(ZkasPaymentState.Settled, Assert.Single(d).State);
    }

    [Fact]
    public void A_stale_or_unsynced_reading_never_settles()
    {
        Assert.Equal(ZkasPaymentState.Processing, Assert.Single(Run(Stale(9_999), 60, [Invoice(60, new ZkasGatewayPayment(Tx, 5, 1_000))])).State);
        Assert.Equal(ZkasPaymentState.Processing, Assert.Single(Run(Unsynced(9_999), 60, [Invoice(60, new ZkasGatewayPayment(Tx, 5, 1_000))])).State);
    }

    /// <summary>
    /// The gateway may withdraw a payment until it reaches the depth the gateway invoice was
    /// created with. If the store later lowers its policy, BTCPay must still wait for that depth,
    /// or it could settle a payment the gateway then withdraws.
    /// </summary>
    [Fact]
    public void The_gateway_invoice_depth_is_a_floor_under_the_store_policy()
    {
        var d = Assert.Single(Run(Fresh(1_100), 10, [Invoice(300, new ZkasGatewayPayment(Tx, 5, 1_000))]));
        Assert.Equal(ZkasPaymentState.Processing, d.State);
        Assert.Equal(300, d.RequiredDepth);
        Assert.Equal(ZkasPaymentState.Settled, Assert.Single(Run(Fresh(1_300), 10, [Invoice(300, new ZkasGatewayPayment(Tx, 5, 1_000))])).State);
    }

    [Fact]
    public void A_settled_payment_is_never_moved_back()
    {
        var id = ZkasReconciler.PaymentId(Tx, Address);
        // Still listed but the reading is stale: stays settled (no decision at all).
        Assert.Empty(Run(Stale(1_000), 60, [Invoice(60, new ZkasGatewayPayment(Tx, 5, 1_000))], new ZkasExistingPayment(id, ZkasPaymentState.Settled, 0)));
        // Gone from the gateway on a fresh reading: still settled.
        Assert.Empty(Run(Fresh(5_000), 60, [], new ZkasExistingPayment(id, ZkasPaymentState.Settled, 60)));
    }

    [Fact]
    public void A_processing_payment_the_gateway_dropped_is_unaccounted_only_on_a_fresh_reading()
    {
        var id = ZkasReconciler.PaymentId(Tx, Address);
        var existing = new ZkasExistingPayment(id, ZkasPaymentState.Processing, 5);
        Assert.Empty(Run(Stale(1_010), 60, [Invoice(60)], existing));
        Assert.Empty(Run(Unsynced(1_010), 60, [Invoice(60)], existing));
        var d = Assert.Single(Run(Fresh(1_010), 60, [Invoice(60)], existing));
        Assert.Equal(ZkasPaymentState.Unaccounted, d.State);
        Assert.False(d.IsNew);
    }

    [Fact]
    public void An_unaccounted_payment_that_returns_is_counted_again()
    {
        var id = ZkasReconciler.PaymentId(Tx, Address);
        var d = Assert.Single(Run(Fresh(1_010), 60, [Invoice(60, new ZkasGatewayPayment(Tx, 5, 1_000))], new ZkasExistingPayment(id, ZkasPaymentState.Unaccounted, 5)));
        Assert.Equal(ZkasPaymentState.Processing, d.State);
        Assert.False(d.IsNew);
    }

    [Fact]
    public void Payments_from_another_order_are_never_taken()
    {
        var foreign = new ZkasGatewayInvoice("inv_x", "someone-else", "zkasdev:qother", 5, 60, 2_000, [new ZkasGatewayPayment(Tx, 5, 1_000)]);
        Assert.Empty(Run(Fresh(5_000), 60, [foreign]));
    }

    [Fact]
    public void Every_address_of_the_order_is_read_and_one_tx_to_two_addresses_is_two_payments()
    {
        var first = Invoice(60, new ZkasGatewayPayment(Tx, 5, 1_000));
        var second = new ZkasGatewayInvoice("inv_2", Order, "zkasdev:qsecond", 5, 60, 2_000, [new ZkasGatewayPayment(Tx, 7, 1_000), new ZkasGatewayPayment(Tx2, 9, 1_001)]);
        var d = Run(Fresh(1_005), 60, [first, second]);
        Assert.Equal(3, d.Count);
        Assert.Equal(3, d.Select(x => x.Id).Distinct().Count());
        Assert.All(d, x => Assert.True(x.IsNew));
    }

    [Fact]
    public void Nothing_changes_when_nothing_changed_and_depth_is_capped_at_the_requirement()
    {
        var id = ZkasReconciler.PaymentId(Tx, Address);
        // Deep and already recorded at the cap: no write on every poll.
        Assert.Empty(Run(Fresh(9_000), 60, [Invoice(60, new ZkasGatewayPayment(Tx, 5, 1_000))], new ZkasExistingPayment(id, ZkasPaymentState.Settled, 60)));
        // Shallow, same depth as recorded: no write.
        Assert.Empty(Run(Fresh(1_020), 60, [Invoice(60, new ZkasGatewayPayment(Tx, 5, 1_000))], new ZkasExistingPayment(id, ZkasPaymentState.Processing, 20)));
        // Depth moved: one update.
        Assert.Single(Run(Fresh(1_021), 60, [Invoice(60, new ZkasGatewayPayment(Tx, 5, 1_000))], new ZkasExistingPayment(id, ZkasPaymentState.Processing, 20)));
    }

    [Fact]
    public void Zero_value_rows_and_a_tip_behind_the_payment_are_harmless()
    {
        Assert.Empty(Run(Fresh(5_000), 60, [Invoice(60, new ZkasGatewayPayment(Tx, 0, 1_000))]));
        var d = Assert.Single(Run(Fresh(900), 60, [Invoice(60, new ZkasGatewayPayment(Tx, 5, 1_000))]));
        Assert.Equal(0, d.Confirmations);
        Assert.Equal(ZkasPaymentState.Processing, d.State);
    }

    [Fact]
    public void A_gateway_that_never_read_the_chain_is_not_fresh()
    {
        Assert.False(new ZkasChainView(0, false, 0, 1_000, null).IsFresh(60));
        Assert.False(new ZkasChainView(5, true, 0, 1_000, null).IsFresh(60));
        Assert.True(new ZkasChainView(5, true, 990, 1_000, null).IsFresh(60));
    }
}
