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

## Commit and native-only delivery guarantees

The existing receipt repository compares the persisted before/after result and publishes an immutable `FlowReceiptVerificationChanged` through BTCPay's `EventAggregator` **only after a successful transaction commit**, outside database retries. The first observation can have revision **0**. Failed/stale writes and rollbacks do not publish. State, reason or amount changes (and changed receipt candidates) advance revisions; changed observation times, retry schedules, failure counters and duplicate inputs alone do not. The event retains the committed safe result, not a later reload of the attempt.

BTCPay's registered native trigger, provider and sender exclusively own routing, subscription filtering, envelope creation, queueing, signing, delivery history, retries and redelivery. This plugin adds **no notification table, dispatcher, queue, history scanner, replay policy or recovery settings**. With no matching active subscription, the native pipeline sends nothing. Subscribing later does not initiate historical publication. Existing all-events subscriptions retain normal native semantics.

Startup reconciliation waits until host startup completes and native subscribers are ready. There is **no startup backfill** of stored receipt results. Ordinary reconciliation still runs: a genuinely new first observation or meaningful revision can publish, but an unchanged stored result is not republished after restart. Receipt evidence, claims, inbound Flow webhook deduplication, verification retry schedules and payment reconciliation remain durable and unchanged; they are not an outbound notification journal.

**Delivery has the same limitations as other native BTCPay store events.** A crash or publication failure after the receipt commit but before native publication/queueing can lose the event permanently. In-memory native provider/sender queues and future retry schedules can also be lost on host restart. The plugin does not inspect history or synthesize another event to compensate. Publication/delivery failure does not undo the committed result or retry payment accounting. The consumer must not assume every committed revision will be delivered or infer a missing payment from an absent event.

Native history shows attempted deliveries and supports native manual redelivery under normal retention; it is not proof of receiver success or guaranteed availability across every failure window. Native redeliveries can duplicate a logical identity. Strict ordering, exactly-once delivery, durable commit-to-publication handoff and guaranteed eventual receiver success are **not** promised. Consumers deduplicate revisions and continue treating BTCPay invoice/payment state as authoritative.

No new migration, notification baseline or store configuration change is introduced. Existing schema and #45 receipt migrations remain intact. Testers who installed the earlier unreleased PR build must use a clean disposable test database (or coherent pre-PR backup); see the [upgrade guide](flow-upgrade.md#018-native-receipt-notification-upgrade).

## Authenticate and consume

Verify the native `BTCPay-Sig: sha256=<hex>` header over the **exact raw HTTP request bytes**, using HMAC-SHA256 with that store webhook's secret and a constant-time comparison. Do not reserialize JSON before verifying. This is the native outbound webhook secret, **not** the Flow inbound secret or API token. Restrict expected store/type/version and invoice/attempt correlation after authentication. Protect secrets and request retention normally.

Persist/deduplicate the logical identity **`(storeId, invoiceId, attemptId, revision)`**, not just `deliveryId`. Store the highest accepted revision per store/invoice/attempt and ignore lower/equal revisions for state updates. Different attempts are separate streams. Native redeliveries can have different delivery IDs; do not fulfill twice. Delivery order across restarts, retries and subscriptions is not guaranteed. Acknowledge promptly with 2xx after durably accepting the diagnostic; do business processing asynchronously.

BTCPay's normal webhook delivery history shows request/result and supports manual redelivery. With automatic redelivery enabled, the pinned host retries network failures, 408, 429 and 5xx after 10 seconds, 1 minute and six 10-minute waits. Ordinary 4xx responses are not retried automatically. Native retries/queues and retention remain host-owned; check the host's UI/history rather than assuming success from a plugin observation. Redelivery after request pruning is unavailable. Webhook delivery failures never reverse, authorize or repeat payment accounting.

## Before release

Use synthetic fixtures and a disposable database/receiver, never production secrets or funds. Run the CI-equivalent gate `nix develop --command bash scripts/ci.sh`, optional wallet helper tests `(cd wallet-signer && npm ci --ignore-scripts --no-audit --no-fund && npm test)`, and `nix flake check --print-build-logs`. Verify package metadata is 0.1.8 and check `SHA256SUMS` in the package directory.

For human staging acceptance, install the candidate on an isolated BTCPay 2.5.x host, subscribe one store, leave another unsubscribed and subscribe an unrelated store. Exercise synthetic pending → held → verified receipts, holds without payments, overpayment review, contradictory provider status and duplicate inputs; inspect only the owning store's native delivery history. Check exact large amounts, null versus zero and unchanged polling silence. Stop/restart between result commit and native delivery; confirm native loss limitations and that the plugin does not republish unchanged stored results. Verify consumer revision deduplication. Return 500 then 2xx and exercise manual redelivery, checking the native signature on every request and ignoring older revisions. Confirm receipt notifications alone produce no payment or invoice-status change. Do not configure a real RPC to make fake chain transactions pass. Real provider/chain-shape acceptance remains separately authorized operator work, not established by synthetic tests.
