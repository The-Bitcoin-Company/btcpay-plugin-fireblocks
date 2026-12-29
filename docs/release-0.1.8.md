# 0.1.8 candidate — native Flow receipt verification webhooks

For BTCPay Server **2.5.x** (target 2.5.0). This is a testable plugin candidate, not deployment or release approval.

## Changes

- Add the opt-in native store event `FireblocksFlowReceiptVerificationChanged` for committed receipt results, including pending and held receipts without a BTCPay payment. Reuse BTCPay subscriptions, signatures, delivery history, retries and redelivery; no custom transport or outbound settings.
- Share a bounded v1 result projection with the owning-store UI. Amounts are exact nullable integer strings, with explicit null-versus-zero semantics and no provider/RPC payloads or secrets.
- Capture first observations and meaningful revisions atomically with receipt persistence. Unchanged polling timestamps, retry schedules and duplicate inputs do not generate transitions. Baseline pre-upgrade attempts without historical notification backfill.
- Recover the commit/native-enqueue gap through a durable safe handoff. Unconfirmed events replay after five minutes, for up to seven days, with logical identity `(storeId, invoiceId, attemptId, revision)`. Native history confirms an HTTP attempt, not receiver success. Duplicate/out-of-order deliveries are possible; consumers must deduplicate.
- Keep receipt verification, fee attribution, payment-credit, Base Sepolia, invoice/payment events, inbound Flow webhooks and wallet/sweep policy unchanged.

See the [event schema and integration guide](flow-receipt-webhooks.md) for subscription setup, pending/held/verified JSON, native signature verification, exact guarantees and pre-release tests. Read the [upgrade instructions](flow-upgrade.md#018-native-receipt-notification-upgrade) before installation. Existing all-events native subscriptions include this new type; specific-event subscriptions must opt in.

## Human review gate

Run `nix develop --command bash scripts/ci.sh`, the optional helper's credential-free tests, and `nix flake check --print-build-logs`. Verify the installable `.btcpay`, `.btcpay.json` and `SHA256SUMS` identify **0.1.8**. Use the non-release artifact for isolated human testing of subscription isolation, recovery, failed delivery/manual redelivery and consumer deduplication. No live credentials, funds, deployment, merge, tag or release are needed for these synthetic checks.

A receipt event, even `verified`, is **not fulfillment authority**. Observed wallet delta can include an additional fee; neither that amount nor receipt finality proves that BTCPay has accepted a payment or settled the invoice. Continue using normal BTCPay invoice/payment status for fulfillment. Real provider/chain-shape confirmation and release publication remain separate manual approval steps.
