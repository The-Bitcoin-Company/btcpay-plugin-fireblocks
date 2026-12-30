# 0.1.8 candidate — native Flow receipt verification webhooks

For BTCPay Server **2.5.x** (target 2.5.0). This is a testable plugin candidate, not deployment or release approval.

## Changes

- Add the opt-in native store event `FireblocksFlowReceiptVerificationChanged` for committed receipt results, including pending and held receipts without a BTCPay payment. Reuse BTCPay subscriptions, signatures, delivery history, retries and redelivery; no custom transport or outbound settings.
- Share a bounded v1 result projection with the owning-store UI. Amounts are exact nullable integer strings, with explicit null-versus-zero semantics and no provider/RPC payloads or secrets.
- Publish immutable first observations (including revision 0) and meaningful revisions through `EventAggregator` only after a successful receipt commit, outside database retries. Unchanged polling timestamps, retry schedules, duplicate inputs, stale writes and rollbacks do not publish. Startup waits for native subscribers and does not backfill stored results.
- Use only BTCPay's native delivery infrastructure: no plugin notification table, migration, baseline, queue, dispatcher, history scanner or replay mechanism. A crash/publication failure in the commit-to-publication gap or loss of native in-memory queues can lose an event. Native redeliveries can duplicate a logical identity `(storeId, invoiceId, attemptId, revision)`; consumers must deduplicate and ignore older revisions. Publication failure never undoes or retries accounting.
- Keep receipt verification, fee attribution, payment-credit, Base Sepolia, invoice/payment events, inbound Flow webhooks and wallet/sweep policy unchanged.

See the [event schema and integration guide](flow-receipt-webhooks.md) for subscription setup, pending/held/verified JSON, native signature verification, exact guarantees and pre-release tests. Read the [upgrade instructions](flow-upgrade.md#018-native-receipt-notification-upgrade) before installation. Existing all-events native subscriptions include this new type; specific-event subscriptions must opt in. Testers who applied the earlier unreleased notification migration must use a clean disposable database or coherent pre-PR backup as described in the upgrade instructions; no automatic removal of real accounting data is performed.

## Human review gate

Run `nix develop --command bash scripts/ci.sh`, the optional helper's credential-free tests, and `nix flake check --print-build-logs`. Verify the installable `.btcpay`, `.btcpay.json` and `SHA256SUMS` identify **0.1.8**. Use the non-release artifact for isolated human testing of subscription isolation, native restart limitations, failed delivery/manual redelivery and consumer deduplication. No live credentials, funds, deployment, merge, tag or release are needed for these synthetic checks.

A receipt event, even `verified`, is **not fulfillment authority**. Observed wallet delta can include an additional fee; neither that amount nor receipt finality proves that BTCPay has accepted a payment or settled the invoice. Continue using normal BTCPay invoice/payment status for fulfillment. Real provider/chain-shape confirmation and release publication remain separate manual approval steps.
