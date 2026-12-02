# End-to-end run

`e2e-infra.sh up` starts a private devnet node, a watch-only `zkas-walletd`, PostgreSQL and the
paths `e2e.py` expects; `e2e.py` then starts `zkas-gateway` and BTCPay Server (Debug build, with
`BTCPAY_DEBUG_PLUGINS` pointing at this plugin) and drives them through the Greenfield API:

- settings: URL validation; a non-admin store owner cannot change the gateway URL (403
  `btcpay.server.canmodifyserversettings`) but can toggle the method; a blank key keeps the stored one;
- S1 exact payment at depth 400 (Processing, then Settled); S2 a USD invoice priced from NonKYC;
  S3 partial then the rest; S4 overpayment; S5 gateway down while the payment lands, then back;
  S7 a wrong gateway key (ZKAS not offered); S8 checkout page and logo; S9 the settings page,
  signed in, including "Test connection";
- the gateway's and BTCPay's totals agree to the sompi.

The paths are those of the build box it was written on. The devnet needs a `zkas-walletd` built
with the devnet anchor depth: `DEFAULT_ANCHOR_DEPTH` is mainnet's 600, devnet/testnet/simnet
consensus requires 6000, so a stock walletd cannot send on any test network.

Last run: 41/41 passed with the plugin installed from its packed `.btcpay` (no debug plugin path), BTCPay Server 2.4.7, node 1.0.12, test-only devnet walletd, gateway 33b9f3f.
