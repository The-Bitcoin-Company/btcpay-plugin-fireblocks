# Flow receipt verification webhooks (v1, plugin 0.1.8)

`FireblocksFlowReceiptVerificationChanged` is a native **store** webhook for changes to a persisted Flow receipt result, including when the invoice has **no BTCPay payment**. It is not a payment-received, payment-settled or invoice-settled event. It does not change Flow's inbound webhook endpoint, verification rules, fees or credit policy.

## Subscribe

In the owning BTCPay store, open **Settings → Webhooks**, create an active webhook with your HTTPS receiver and a generated native webhook secret, select the specific event **Fireblocks Flow receipt verification changed**, and enable automatic redelivery if desired. Save it before generating test observations. The same setup is available through the normal Greenfield store-webhook API: use `authorizedEvents.specificEvents: ["FireblocksFlowReceiptVerificationChanged"]` with `authorizedEvents.everything: false`.

No Fireblocks outbound URL, token, credential or delivery setting is added. A store with no matching active subscription receives nothing. Native subscriptions to **all events** also include this event; choose specific events if that is not wanted. Other stores cannot subscribe to this store's receipts. Store webhook permissions and BTCPay's native destination protections apply. Subscribing grants no payment, wallet or spending authority.

## Schema

The standard native envelope contains `deliveryId`, `webhookId`, `originalDeliveryId`, `isRedelivery`, `type`, `timestamp` and `storeId`. `timestamp` is the native Unix-seconds delivery timestamp, **not** receipt observation time. The plugin adds:

| Field | v1 meaning |
| --- | --- |
| `schemaVersion` | Integer `1`. Ignore unknown additional fields; do not infer a future version's meaning. |
| `invoiceId` | Owning store's BTCPay invoice ID. |
| `receipt.attemptId` | Immutable plugin attempt ID; a later attempt is a distinct revision stream. |
| `receipt.state` | `pending`, `held`, or `verified`. Untouched historical UI results can be `not_observed`, but are not notified. |
| `receipt.reason` | One of the closed reason strings below, never an exception/provider message. |
| `receipt.observedAt` | UTC ISO-8601 observation timestamp (`Z` or `+00:00`); nullable in the shared result contract. Emitted observations have a value. |
| `receipt.revision` | Nonnegative integer revision scoped to the attempt. The first observation can be revision **0**. Not a delivery counter. |
| `receipt.reportedAmountAtomic` | Nullable exact base-10 **integer string** of Flow-reported USDC atoms, not a JSON number. |
| `receipt.verifiedAmountAtomic` | Nullable exact base-10 integer string of observed recipient wallet delta. Evidence can exist while held. |
| `receipt.retryAt` | Nullable UTC ISO-8601 next verification retry time at this revision's commit; **not** a webhook retry time or a live polling schedule. |

USDC has **6 decimals**: `"25000000"` means 25 USDC. Preserve arbitrary precision, including values larger than JavaScript's safe integer range; never parse through floating point. Unknown/unavailable **null is not zero**. `"0"` is explicit observed zero. A signed reported amount can represent invalid provider evidence, not credit. Malformed/unbounded amount text is projected as null. No raw Flow/RPC data, proof, transaction signatures, wallet keys, customer details, URLs, credentials, internal errors or competing-store claim identities are included.

Reason vocabulary (case-sensitive): `AwaitingProvider`, `ConfigurationMissing`, `ConfigurationInvalid`, `RpcUnavailable`, `NotFinalized`, `InvalidSignature`, `WrongNetwork`, `UnsupportedTransaction`, `FailedTransaction`, `IncompleteMetadata`, `StaleTransaction`, `UncertainTime`, `UnsupportedDestination`, `AtaCreationUnsupported`, `WrongAssetOrOwner`, `AmbiguousMovements`, `AmountMismatch`, `BindingChanged`, `SignatureConflict`, `FinalizedReceipt`, `ProviderEvidenceHeld`, `MerchantFeeAttributionUnsupported`, `OverpaymentReview`, `ProviderTerminal`, `ProviderUnavailable`.

The observed wallet delta may include an **additional fee**; it is not automatically invoice principal or spendable/credited balance. Neither a non-null amount nor a verification event, including `verified`, authorizes fulfillment. Proof can commit before BTCPay inserts or accepts a payment. **BTCPay remains authoritative for payment/invoice status**: use the normal invoice/payment events and authenticated BTCPay invoice API for fulfillment decisions. The consumer must not independently credit an invoice from this diagnostic event.

## Synthetic examples

Envelope IDs and times below are illustrative. These are three revisions of one synthetic attempt, not a promise that every receipt follows this sequence.

### Pending (no payment)

```json
{
  "deliveryId": "delivery-pending", "webhookId": "webhook-fixture",
  "originalDeliveryId": "delivery-pending", "isRedelivery": false,
  "type": "FireblocksFlowReceiptVerificationChanged", "timestamp": 1798502400,
  "storeId": "store-fixture", "schemaVersion": 1, "invoiceId": "invoice-fixture",
  "receipt": {
    "attemptId": "attempt-fixture", "state": "pending", "reason": "NotFinalized",
    "observedAt": "2026-12-29T00:00:00Z", "revision": 2,
    "reportedAmountAtomic": "25000000", "verifiedAmountAtomic": null,
    "retryAt": "2026-12-29T00:01:00Z"
  }
}
```

### Held (evidence is not credit)

```json
{
  "deliveryId": "delivery-held", "webhookId": "webhook-fixture",
  "originalDeliveryId": "delivery-held", "isRedelivery": false,
  "type": "FireblocksFlowReceiptVerificationChanged", "timestamp": 1798502460,
  "storeId": "store-fixture", "schemaVersion": 1, "invoiceId": "invoice-fixture",
  "receipt": {
    "attemptId": "attempt-fixture", "state": "held", "reason": "AmountMismatch",
    "observedAt": "2026-12-29T00:01:00Z", "revision": 3,
    "reportedAmountAtomic": "25000000", "verifiedAmountAtomic": "0",
    "retryAt": "2026-12-29T00:16:00Z"
  }
}
```

`OverpaymentReview` uses the same held contract, retaining the actual gross receipt (for example `"28000000"`). There need not be a payment or reservation. Contradictory provider lifecycle reads preserve existing receipt evidence and can retain the existing hold reason.

### Verified (still consult BTCPay payment/invoice state)

```json
{
  "deliveryId": "delivery-verified", "webhookId": "webhook-fixture",
  "originalDeliveryId": "delivery-verified", "isRedelivery": false,
  "type": "FireblocksFlowReceiptVerificationChanged", "timestamp": 1798503360,
  "storeId": "store-fixture", "schemaVersion": 1, "invoiceId": "invoice-fixture",
  "receipt": {
    "attemptId": "attempt-fixture", "state": "verified", "reason": "FinalizedReceipt",
    "observedAt": "2026-12-29T00:16:00Z", "revision": 4,
    "reportedAmountAtomic": "25000000", "verifiedAmountAtomic": "25000000",
    "retryAt": null
  }
}
```

## Commit, recovery and delivery guarantees

The existing receipt repository writes an immutable safe notification snapshot in the **same plugin transaction** as the first result or a meaningful revision change. Failed/stale writes and rollbacks produce no event. State, reason or amount changes (and changed receipt candidates) advance revisions; changed observation times, retry schedules, failure counters and duplicate inputs alone do not. Snapshots are not replaced with the latest attempt when delivered, so an older revision never acquires newer evidence.

The existing periodic reconciliation worker drains up to 100 due notification snapshots per pass (normally once a minute), separately from payment accounting. It publishes through BTCPay's `EventAggregator` and registered native webhook trigger; the native provider constructs envelopes and the native sender handles delivery. It snapshots matching active webhook IDs before initial publication. With no active subscriber, it completes the handoff without publishing; subscribing later does not initiate a backfill. Removed, disabled or unsubscribed targets stop requiring delivery.

**A native enqueue is in memory, not a durable acknowledgement.** The plugin retains the snapshot until each still-active initial target has matching native delivery history for the complete logical identity. History records a native HTTP **attempt**, including an unsuccessful one; it does not prove consumer acceptance. Unconfirmed handoffs become eligible for replay after **5 minutes**, including after restart. A database compare-and-set lease reduces concurrent dispatch, but is not an exactly-once guarantee.

Recovery is bounded to **7 days from snapshot creation**, below the pinned host's 60-day request-body pruning boundary. After that, the snapshot remains in `"Fireblocks".fireblocks_receipt_notifications` with `abandoned_at` set, without further automatic publication. A generic warning asks for operator inspection. Inspect this safe snapshot together with native webhook history and receiver records; preserve accounting and consumer deduplication. Retention/cleanup of abandoned snapshots is operator-owned. There is no automatic replay of old history or a force-credit/revision-reset operation.

Within that recovery window, committed subscribed changes are retried until native attempt history confirms handoff or the subscription is withdrawn. Duplicates are possible after a crash, concurrent lease expiry, partial fanout, the HTTP-send/history-save gap or native redelivery. A replay uses normal native routing: it can also reach a newly added subscription and duplicate a previously confirmed target. These are the **same logical event**, not new verification transitions. No exactly-once delivery, strict ordering, exact original-recipient-only replay, unlimited recovery or guaranteed eventual receiver success is claimed. Once history confirms handoff, automatic retry/redelivery belongs entirely to BTCPay; a host restart can lose its in-memory future retry schedule. Failed deliveries remain inspectable/manually redeliverable under normal native retention.

Upgrade creates an empty notification table and baselines every existing attempt without sending notifications, including never-observed attempts. An unchanged first post-upgrade poll does not emit historical state; a subsequent meaningful revision change can emit. New attempts publish their first persisted observation, including revision 0. No subscription or checkout configuration is changed. Back up host/plugin state coherently and do not mix old and new binaries; see the [upgrade guide](flow-upgrade.md).

## Authenticate and consume

Verify the native `BTCPay-Sig: sha256=<hex>` header over the **exact raw HTTP request bytes**, using HMAC-SHA256 with that store webhook's secret and a constant-time comparison. Do not reserialize JSON before verifying. This is the native outbound webhook secret, **not** the Flow inbound secret or API token. Restrict expected store/type/version and invoice/attempt correlation after authentication. Protect secrets and request retention normally.

Persist/deduplicate the logical identity **`(storeId, invoiceId, attemptId, revision)`**, not just `deliveryId`. Store the highest accepted revision per store/invoice/attempt and ignore lower/equal revisions for state updates. Different attempts are separate streams. Native redeliveries and recovery re-enqueues can have different delivery IDs; do not fulfill twice. Delivery order across restarts, retries and subscriptions is not guaranteed. Acknowledge promptly with 2xx after durably accepting the diagnostic; do business processing asynchronously.

BTCPay's normal webhook delivery history shows request/result and supports manual redelivery. With automatic redelivery enabled, the pinned host retries network failures, 408, 429 and 5xx after 10 seconds, 1 minute and six 10-minute waits. Ordinary 4xx responses are not retried automatically. Native retries/queues and retention remain host-owned; check the host's UI/history rather than assuming success from a plugin observation. Redelivery after request pruning is unavailable. Webhook delivery failures never reverse, authorize or repeat payment accounting.

## Before release

Use synthetic fixtures and a disposable database/receiver, never production secrets or funds. Run the CI-equivalent gate `nix develop --command bash scripts/ci.sh`, optional wallet helper tests `(cd wallet-signer && npm ci --ignore-scripts --no-audit --no-fund && npm test)`, and `nix flake check --print-build-logs`. Verify package metadata is 0.1.8 and check `SHA256SUMS` in the package directory.

For human staging acceptance, install the candidate on an isolated BTCPay 2.5.x host, subscribe one store, leave another unsubscribed and subscribe an unrelated store. Exercise synthetic pending → held → verified receipts, holds without payments, overpayment review, contradictory provider status and duplicate inputs; inspect only the owning store's native delivery history. Check exact large amounts, null versus zero and unchanged polling silence. Stop/restart between result commit and native delivery; confirm recovery and consumer deduplication. Return 500 then 2xx and exercise manual redelivery, checking the native signature on every request and ignoring older revisions. Confirm receipt notifications alone produce no payment or invoice-status change. Do not configure a real RPC to make fake chain transactions pass. Real provider/chain-shape acceptance remains separately authorized operator work, not established by synthetic tests.
