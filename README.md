# ZKas plugin for BTCPay Server

Accept shielded ZKAS payments in BTCPay Server. Every invoice gets its own shielded address; the
payment is private on chain, and BTCPay keeps the books exactly as it does for any coin.

```
customer wallet ──pays──▶ ZKAS chain
                               │
          zkas-walletd (watch-only, your viewing key) ── reads settled history
                               │
          zkas-gateway  ── one address per invoice, payments, chain tip
                               │  HTTP, API key
          BTCPay Server + this plugin ── invoices, checkout, accounting, webhooks to your shop
```

BTCPay Server never holds a key that can spend. The viewing key lives only in your gateway and
your watch-only `zkas-walletd`.

## Requirements

- BTCPay Server 2.4.7 or newer.
- A ZKas node, `zkas-walletd` and `zkas-gateway` that you run (they can sit on the BTCPay host).
- The wallet you are paid into must not be used to pay your own invoices: a wallet's settled
  history does not list its own sends as receipts, so such a payment is never seen.

## 1. Run the gateway

1. Get the viewing key of the wallet you want to be paid into. From its seed (read from standard
   input, so it stays out of your shell history):

   ```
   cargo run --release -p zkas-payment-gateway --example viewing_key -- mainnet < seed.hex
   ```

   It prints `ZKAS_GATEWAY_FVK=…` and the first invoice address, which you can compare with your
   wallet. The viewing key cannot spend, but it shows every payment you receive: protect it.

2. Register it as a watch-only wallet in your `zkas-walletd` (`POST /api/wallet/watch` with
   `fvk_hex` and a birthday), under a wallet token of your choice.

3. Start `zkas-gateway` with:

   ```
   ZKAS_GATEWAY_FVK=<96-byte hex>
   ZKAS_GATEWAY_NETWORK=mainnet
   ZKAS_GATEWAY_API_KEY=<long random secret>
   ZKAS_GATEWAY_WEBHOOK_SECRET=<long random secret>
   ZKAS_GATEWAY_PUBLIC_URL=http://127.0.0.1:8510
   ZKAS_GATEWAY_LISTEN=127.0.0.1:8510
   ZKAS_GATEWAY_STATE=/var/lib/zkas-gateway/state.json
   ZKAS_WALLETD_URL=http://127.0.0.1:8501
   ZKAS_WALLET_TOKEN=<the watch-only wallet token>
   ```

   Keep it on a private address (loopback or your private network). Back up the state file: it
   maps addresses to invoices.

## 2. Enable ZKAS in the store

Server admins see **ZKas** under the store's wallets. Enter the gateway URL and API key, press
**Test connection**, then **Save**. Only a server admin can set or change the gateway URL and key,
from the page or the Greenfield API: BTCPay connects to that URL from the server's own network.

Greenfield:

```
PUT /api/v1/stores/{storeId}/payment-methods/ZKAS-CHAIN
{ "enabled": true, "config": { "gatewayUrl": "http://127.0.0.1:8510", "apiKey": "…", "settlementDepth": null } }
```

An empty `apiKey` keeps the stored one, as long as the URL is unchanged.

## When is a payment settled

ZKas makes about one block a second. A payment counts as settled when it is this many DAA (about
seconds) deep:

| Store speed policy | Depth |
|---|---|
| High | 10 |
| Medium | 60 |
| Low-medium | 300 |
| Low | 600 |

A custom depth (1 to 100,000) replaces the policy. The gateway reports a payment only from the
wallet's settled history, which trails the tip by about 200, so payments usually arrive already
past the high and medium depths.

Safety rules the plugin enforces:

- A payment is settled only on a fresh reading: the wallet is synced and the gateway read the
  chain within the last 60 seconds. A gateway that is down or rescanning settles nothing.
- The depth is also sent to the gateway with each invoice; the gateway may withdraw a payment
  that the chain drops only below that depth, so nothing BTCPay settles can be withdrawn later.
- A payment the gateway stops listing before it settles is marked unaccounted (the invoice
  re-opens); a settled payment is never moved back.
- Every address the gateway returns is checked before a customer sees it: shielded, the right
  network, a valid checksum, and issued for this invoice.
- BTCPay never follows a redirect from the gateway and reads at most 16 MB from it.
- Plain `http` is accepted only for a gateway on this machine or a private network; anything else
  must be `https`, so the API key never crosses the internet unencrypted.
- The checkout link is `zkas:<address>?amount=<due>&memo=Invoice%20<id>`: the memo travels encrypted
  to you only, so your wallet shows which order each payment was for.

## Price

ZKAS is priced from NonKYC (rate source `zkasnonkyc`, named so it can never clash with a source
BTCPay ships itself): `ZKAS_BTC = zkasnonkyc(ZKAS_USDT) / zkasnonkyc(BTC_USDT)`, then BTC to your
store currency with your usual source. A book with no bid or ask, a crossed book, or one whose
bid and ask are more than 20% apart gives no price, and BTCPay then does not offer ZKAS for a
fiat-priced invoice. You can replace the rule in the store's rate settings.

## Limits

- Refunds and payouts are not automated: refund from your own wallet.
- Payments that arrive after BTCPay stops watching an invoice (its monitoring window) are kept by
  the gateway and shown there, not in BTCPay.
- Stores owned by different people should each use their own gateway: one gateway is one wallet.

## Development

```
git clone --recurse-submodules https://zkas.info/code/btcpay.git zkas-btcpay-plugin
cd zkas-btcpay-plugin
dotnet test Tests/BTCPayServer.Plugins.Zkas.Tests.csproj
```

BTCPay Server's source is a submodule pinned to the release the plugin is built against (v2.4.7).
To run BTCPay with the plugin from source, build it in Debug and start BTCPay with
`BTCPAY_DEBUG_PLUGINS=<path to BTCPayServer.Plugins.Zkas.dll>`. To build the installable package:

```
dotnet build Plugins/Zkas/BTCPayServer.Plugins.Zkas.csproj -c Release
dotnet run -c Release --project submodules/btcpayserver/BTCPayServer.PluginPacker -- \
  Plugins/Zkas/bin/Release/net10.0 BTCPayServer.Plugins.Zkas dist
```

`e2e/` holds the end-to-end run used before each release (private devnet; see its README).
