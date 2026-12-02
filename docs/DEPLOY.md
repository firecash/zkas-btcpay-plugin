# Deploying ZKAS for BTCPay Server

Three services next to BTCPay Server, all on loopback. None of them can spend.

| Service | Listens | Holds |
|---|---|---|
| `kaspad` (ZKas node), or a node you trust | 127.0.0.1:16110 gRPC | the chain |
| `zkas-walletd --no-custodial` | 127.0.0.1:8501 | your viewing key, as a watch-only wallet |
| `zkas-gateway` | 127.0.0.1:8510 | your viewing key, the invoice ↔ address map |

`zkas-walletd` scans locally, so it can use a remote node without telling it which payments are yours.
Running your own node is still better: no one else can see when you look.

## 1. Accounts and directories

```
useradd --system --home /var/lib/zkas --shell /usr/sbin/nologin zkas
install -d -o zkas -g zkas -m 700 /var/lib/zkas/walletd /var/lib/zkas/gateway /etc/zkas
```

## 2. Viewing key

On a machine that has the wallet seed (64 hex characters in `seed.hex`):

```
cargo run --release -p zkas-payment-gateway --example viewing_key -- mainnet < seed.hex
```

Copy only the `ZKAS_GATEWAY_FVK=` line to the server. Never copy the seed. Compare the printed first
invoice address with one your wallet derives, so you know the key is the right one.

## 3. Watch-only wallet

`/etc/systemd/system/zkas-walletd.service`:

```ini
[Unit]
Description=ZKas wallet daemon (watch-only, for BTCPay)
After=network-online.target

[Service]
User=zkas
ExecStart=/usr/local/bin/zkas-walletd --network mainnet --rpc-server 127.0.0.1:16110 \
  --listen 127.0.0.1:8501 --wallet-dir /var/lib/zkas/walletd --no-custodial --no-auto-consolidate
Restart=always
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=true
ReadWritePaths=/var/lib/zkas/walletd
PrivateTmp=true

[Install]
WantedBy=multi-user.target
```

`--no-custodial` refuses every seed endpoint (create, import, send, reveal, sign): this daemon can only
watch. Register the key once, under a long random token, with a birthday shortly before the wallet
first received money (a DAA score; 0 scans from genesis):

```
TOKEN=$(head -c 24 /dev/urandom | xxd -p -c 48)
curl -s -H "x-wallet-token: $TOKEN" -H 'content-type: application/json' \
  -d '{"fvk_hex":"<96-byte hex>","birthday":<daa score>}' http://127.0.0.1:8501/api/wallet/watch
```

## 4. Gateway

`/etc/zkas/gateway.env` (mode 600, owner zkas):

```
ZKAS_GATEWAY_FVK=<96-byte hex>
ZKAS_GATEWAY_NETWORK=mainnet
ZKAS_GATEWAY_API_KEY=<long random secret: head -c 32 /dev/urandom | xxd -p -c 64>
ZKAS_GATEWAY_WEBHOOK_SECRET=<another long random secret>
ZKAS_GATEWAY_PUBLIC_URL=http://127.0.0.1:8510
ZKAS_GATEWAY_LISTEN=127.0.0.1:8510
ZKAS_GATEWAY_STATE=/var/lib/zkas/gateway/state.json
ZKAS_WALLETD_URL=http://127.0.0.1:8501
ZKAS_WALLET_TOKEN=<the token from step 3>
```

`/etc/systemd/system/zkas-gateway.service`:

```ini
[Unit]
Description=ZKas payment gateway (for BTCPay)
After=zkas-walletd.service
PartOf=zkas-walletd.service

[Service]
User=zkas
EnvironmentFile=/etc/zkas/gateway.env
ExecStart=/usr/local/bin/zkas-gateway
Restart=always
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=true
ReadWritePaths=/var/lib/zkas/gateway
PrivateTmp=true

[Install]
WantedBy=multi-user.target
```

`PartOf` makes a walletd restart restart the gateway too (a gateway left stopped after a walletd
restart is how a live shop once missed payments for days).

Back up `/var/lib/zkas/gateway/state.json`: it maps every address to its invoice. If it is lost
and the wallet has already been paid, the gateway refuses to start until you restore it, rather than
re-issue old addresses.

## 5. Plugin

Install `BTCPayServer.Plugins.Zkas.btcpay` from **Server Settings → Plugins → Upload plugin**, restart
BTCPay, then in the store: **Wallets → ZKas**, gateway URL `http://127.0.0.1:8510`, the API key from
step 4, **Test connection**, **Save**.

If BTCPay runs in Docker, the gateway is not on the container's loopback: bind the gateway to the
Docker bridge address instead (e.g. `ZKAS_GATEWAY_LISTEN=172.17.0.1:8510`), firewall that port from
everything but the BTCPay container, and enter that URL in the store.

## 6. Check it

- Store page shows the gateway's network, "Wallet synced: yes" and a recent chain reading.
- Create a small invoice in ZKAS and pay it from another wallet (never from the receiving wallet).
  It shows as Processing about 3–4 minutes after the payment and Settled at the store's depth.
- `journalctl -u zkas-gateway` should be quiet; `gateway wallet observer:` lines mean walletd is unreachable.
