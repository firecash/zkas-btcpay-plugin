# Changelog

## 0.1.1 — 3 Dec 2026

- The plugin declares its version. Built from a git checkout it reported 0.1.0.0 (BTCPay cannot
  parse an informational version carrying `+<commit>` and fell back to the assembly version).

## 0.1.0 — 3 Dec 2026

First release. Accept shielded ZKAS in BTCPay Server 2.4.7+ through a self-hosted `zkas-gateway`
(gateway commit 024f019 or later: it adds the merchant reads this plugin uses).

- Payment method `ZKAS-CHAIN`: one shielded address per invoice; every address checked (checksum,
  shielded version, network) before display; payment link with amount and an invoice memo.
- Settlement by depth (store speed policy 10/60/300/600 DAA, or custom), only on a fresh, synced
  gateway reading; settled payments are never reversed; shallow payments the chain drops are
  marked unaccounted.
- Store settings page and Greenfield config; the gateway URL and key are server-admin only; plain
  http only on this machine or a private network; no redirects followed.
- ZKAS price from NonKYC (`zkasnonkyc`), refused when the book is one-sided, crossed or > 20% wide.
- Tests: 64 unit; end-to-end 41/41 on a private devnet with the packed plugin installed.
