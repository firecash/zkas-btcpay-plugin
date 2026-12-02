# Security model

## Who holds what

| Part | Holds | Can | Cannot |
|---|---|---|---|
| Your wallet (seed) | spending key | spend | — |
| `zkas-walletd` (watch-only) | viewing key | see every payment you receive | spend |
| `zkas-gateway` | viewing key, API key, invoice ↔ address map | issue addresses, report payments | spend |
| BTCPay + this plugin | gateway URL and API key (store settings) | create invoices, read their payments | see payments to other addresses, spend |

A compromised BTCPay Server cannot move funds. It can read the payments of invoices it asks
about, and, with the API key, create gateway invoices.

## Threats and what stops them

| Threat | Mitigation | Where |
|---|---|---|
| A store owner points BTCPay at an internal URL (SSRF) | Setting or changing the gateway URL or key needs server-admin rights, in the UI and in the Greenfield API (`btcpay.server.canmodifyserversettings`) | `ZkasPaymentMethodHandler.ValidatePaymentMethodConfig`, `UIZkasStoreController` |
| The stored key is sent to a new URL | A blank key keeps the stored one only when the URL is unchanged | same |
| A gateway bug or a wrong gateway hands out a bad address | Every address is checked before display: shielded version, 43-byte payload, checksum, network prefix allowed for this BTCPay network (mainnet BTCPay accepts only `zkas:`) | `ZkasAddress`, `ConfigurePrompt` |
| A gateway answer for a different order, amount or depth | Refused; ZKAS is not offered on that invoice | `ConfigurePrompt` |
| Payments of one order credited to another | Payments are read only from gateway invoices whose order id is the BTCPay invoice id | `ZkasReconciler` |
| The gateway (or anything in between) redirects BTCPay elsewhere | Redirects are never followed; answers over 16 MB are refused | `ZkasPlugin` HTTP client |
| The API key sent in the clear | `http` only for loopback, private or link-local addresses and single-label names; `https` otherwise | `ZkasConfigValidator` |
| The gateway restarts without its state and re-issues old addresses | It refuses to start when the watched wallet has already been paid; BTCPay would also refuse an address already tracked by another invoice | gateway `main`, BTCPay `CheckPaymentMethodConflicts` |
| Precision loss on amounts | Amounts travel as decimal strings in sompi; scores must be JSON integers; anything else is an error, never a default (a missing DAA score must not read as 0, which would look infinitely deep) | `ZkasGatewayClient` |
| Settling on a stale or partial view (gateway down, wallet rescanning) | Settle only on a reading that is synced and at most 60 s old by the gateway's own clock | `ZkasChainView.IsFresh` |
| A shallow payment reorged out or double-spent | The gateway withdraws payments the chain no longer shows while they are shallower than the invoice's required depth; BTCPay marks them unaccounted, and the invoice re-opens | gateway `retract_absent_shallow`, `ZkasReconciler` |
| A settled payment withdrawn afterwards | The settle depth is never below the depth the gateway invoice was created with, which is the gateway's withdrawal limit; settled is never moved back | `ZkasReconciler` |
| One transaction paying several invoices | The gateway credits each address its own output (`credits[]`), and refuses a row whose parts do not add up | gateway `row_payments` |
| A thin or broken market prices goods wrongly | No price from a one-sided, crossed or hollow book (bid/ask more than 20% apart): ZKAS is then not offered on fiat invoices | `NonKycRateProvider` |
| Timing attacks on the gateway API key | Constant-time comparison | gateway `secret_eq` |

## Known limits

- **Deep reorgs.** A reorg deeper than the settlement depth (a majority-hashrate attack) can undo
  a settled payment. Choose a depth to match the value at risk. The OTC desk's reorg guard, which
  stops crediting when many chain blocks are removed at once, is not yet in the gateway.
- **The API key is stored in BTCPay's database** in the store's settings, like Lightning
  connection strings. Store owners of that store can read it through the Greenfield API.
- **One gateway is one wallet.** Stores owned by different people should each have their own.
- **Payments from the receiving wallet itself are never seen**, because a wallet's settled
  history does not list its own sends as receipts.
- **Late payments** after BTCPay stops monitoring an invoice are visible only in the gateway.
