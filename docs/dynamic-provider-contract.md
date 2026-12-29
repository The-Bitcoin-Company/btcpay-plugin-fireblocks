# Dynamic Flow v0 provider contract

## Evidence and verification boundary

This is a documentation-backed contract review, not a production acceptance result. No credentialed
provider calls, source attachment, quote, signing, broadcast, payment, or transfer were performed.
Issue #10's settlement implementation is present via merged PR #12.

Authoritative sources (Dynamic-maintained; initial contract retrieved 2026-11-04, testnet/API guide rechecked for 0.1.3):

- [Supported chains / testnets](https://www.dynamic.xyz/docs/flow/supported-chains#testnets): EVM Base Sepolia `84532`, Circle test USDC `0x036CbD53842c5426634e7929541eC2318f3dCF7e`; API guide documents top-level `disableSwaps: true` for same-token checkout. See the [staging design and pending human release gate](base-sepolia.md).

- [API guide](https://www.dynamic.xyz/docs/flow/api.md): base URL, authentication, paths,
  creation/read envelopes, amount units, server-only fields and Solana chain identity.
- [Payment links](https://www.dynamic.xyz/docs/flow/payment-links.md): enterprise enablement,
  hosted origin, CORS registration, fixed payment mode and link capability security.
- [API token permissions](https://www.dynamic.xyz/docs/platform/console/api-token-permissions.md#flow-permissions):
  `flow.write` covers both payment-link creation and server reads (not an invented `flow.read` scope).
- [Access and data](https://www.dynamic.xyz/docs/flow/security.md): server/payer field visibility.
- [Settlements](https://www.dynamic.xyz/docs/flow/settlements.md): delivered evidence and optional fields.
- [Circle USDC contract addresses](https://developers.circle.com/stablecoins/usdc-contract-addresses):
  issuer-authoritative Solana mainnet mint (distinct from Solana devnet USDC).
- [Screening](https://www.dynamic.xyz/docs/flow/screening.md): risk semantics, including unscreened sources.
- [Flow webhooks](https://www.dynamic.xyz/docs/flow/webhooks.md): event envelopes, axes and examples.
- [Webhook setup](https://www.dynamic.xyz/docs/platform/console/webhooks/setup.md): secret and HMAC validation.
- [Public OpenAPI](https://app.dynamic.xyz/api-docs/public-api.yaml): `Flow`, `FlowSettlementData`,
  `FlowExecutionStateEnum`, `FlowSettlementStateEnum`, `FlowRiskStateEnum`,
  `FlowPaymentLinkCreateRequest` and `FlowPaymentLinkCreateResponse`. Its metadata version is `1.0.0`;
  the HTTP API prefix is **v0**, not v1. The generated server GET path uses `{mode}` in the spec;
  the API guide explicitly corrects that segment to the **flow ID**.

The fixtures in `tests/BTCPayServer.Plugins.Fireblocks.Tests/Fixtures/Dynamic/` are public documentation
examples or schema-derived examples, **not captured live responses**:

| Fixture | Origin / changes |
| - | - |
| `hosted-link.json` | API guide's abridged hosted-link response; public example IDs/URL retained |
| `execution.json` | Flow webhooks' source-attached example; formatting only |
| `settlement.json` | Flow webhooks' completed Solana example; placeholder transaction retained |
| `risk.json` | Constructed from documented envelope and risk transition; synthetic IDs |
| `flow-read.json` | Constructed from OpenAPI `Flow`/`FlowSettlementData` and API guide; synthetic memo, destination, transaction IDs; deliberately different USD valuation to prove it is not credited |
| `flow-read-base-sepolia.json` | Schema-derived Base Sepolia completed-read/quote fixture with synthetic identities, recipient and transaction; **not** an observed staging capture |
| `reported-base-sepolia-usd-shape.json` | Reconstructed from the review's missing normalized metadata and event amount `2004137` / estimate `1.9999996962529072`, plus public server schema; quote target, identities and receipt are synthetic assumptions for tests, **not a captured authenticated tenant GET** |

None contains a usable credential or proof of a real payment. Documentation-backed fixtures do not
establish that a particular enabled tenant deploys precisely this schema. Capture sanitized,
non-payment responses and signed test deliveries with provider-approved access before acceptance.

## Endpoints, credentials and setup

- Base: `https://app.dynamic.xyz/api/v0`. Environment is a path parameter, not a separate sandbox
  hostname. No alternate regional or staging base has been verified. The API guide documents Base
  Sepolia as the supported testnet, not Solana devnet. Version 0.1.3 retains live Solana mainnet as the default and adds an explicit fixed Base Sepolia opt-in. The [canonical configuration reference](../README.md#fireblocks-flow-configuration) defines activation and reset; there is no separate testnet endpoint or server-wallet prerequisite.
- Create: `POST /server/{environmentId}/payment-links`, JSON body. Amount is a decimal USD string;
  settlement/destination configuration, memo, `expiresIn` (seconds), and `baseUrl` match the existing
  request factory. Mode is implicitly `payment`, not a request field. Response is `{flow, paymentUrl}`.
- Read: `GET /server/{environmentId}/flow/{flowId}`. Response is the **bare flow**, not `{flow}`.
- Both use `Authorization: Bearer <environment API token>` with **`flow.write`**. Enable enterprise
  Flow/payment links in the chosen environment and register `https://pay.dynamicauth.com` as a CORS
  origin. API tokens stay server-side; the hosted URL/flow ID are payer capabilities, not public IDs.
- Do not use the anonymous `/sdk/.../flow/...` payer read for accounting: it omits server-only
  destination/settlement configuration and settlement transaction hash. Never send a server Bearer
  credential to SDK endpoints.
- Register `https://<btcpay-origin>/stores/<store-id>/fireblocks/webhook` using the Dynamic Console,
  subscribe to execution/settlement/risk updates, and store that webhook's secret separately from the
  API token. Reception requires no Bearer token or API scope. Verify `x-dynamic-signature-256` against
  HMAC-SHA256 of the exact raw body; documented format is `sha256=<hex>`.
- Console registration avoids assuming webhook-management API scopes. If provisioning via API is
  required later, separately verify its administrative permissions; `flow.write` is not asserted to
  grant webhook management.

## Live quote peg and optional merchant fee

The public API guide and OpenAPI `FlowPaymentLinkCreateRequest` → `FlowCreateRequest` document optional top-level `pegStablecoins` and `feeConfig`. New live USD → Solana USDC hosted links set the peg to true; Base Sepolia omits both fields. The [canonical store settings](../README.md#merchant-fee-pilot) define a default-off, explicit opt-in of 1–20 integer bps, with 20 bps serialized as one same-destination Solana recipient and numeric `percentage: 0.002`. Amount remains the invoice due and live swaps remain available. Neither field is retrofitted onto legacy/in-flight links.

[Fees API](https://www.dynamic.xyz/docs/flow/fees) and [route limitations](https://www.dynamic.xyz/docs/flow/adding-your-own-fee) explain direct-wallet/exchange exclusions, provider-specific coverage and possible zero-fee deposit routes. Same-address fee acceptance, payer presentation and principal/fee distinction remain **unverified in this tenant**. No authenticated provider calls or funds were used for this change. See the [operator matrix and design](flow-quote-fee.md); do not infer guaranteed net USDC or collectibility. Reconciliation and accounting still consume only exact delivered principal evidence; this change adds no fee record, tolerance, claims or sweep behavior.

## Events and state policy

The envelope uses `eventId` (deduplication), `messageId` (delivery), `eventName`, top-level
`environmentId`, and `data.flowId`. `data` contains `axis`, `previousState`, `newState`, `timestamp`,
plus optional `additionalData`. Memo is **not** in webhooks. Verified notifications only trigger a
fresh authenticated server read; event additional data never directly authorizes invoice credit.
Wrong-environment envelopes are rejected. Newly introduced axis states can still wake reconciliation,
but the read must pass all settlement checks.

| Axis | Published vocabulary |
| - | - |
| Execution | `initiated`, `source_attached`, `quoted`, `signing`, `broadcasted`, `source_detected`, `source_confirmed`, `cancelled`, `expired`, `failed` |
| Settlement (guide) | `none`, `settling`, `completed`, `failed` |
| Settlement (additional OpenAPI members) | `routing`, `bridging`, `swapping` |
| Risk (guide) | `unknown`, `cleared`, `blocked` |
| Risk (additional OpenAPI members) | `pending`, `review` |

### Reset and abandoned checkouts

Rechecked the [lifecycle](https://www.dynamic.xyz/docs/flow/lifecycle-walkthrough.md) and [expiry/cancellation](https://www.dynamic.xyz/docs/flow/expiry-and-cancellation.md) references for the reset follow-up. Neither defines an API execution state `abandoned`. Do not infer a terminal state from that Console label: use the authenticated server read bound to the attempt's environment, Flow ID, mode, invoice/attempt memo, original settlement configuration and destination. Documented `expired` means expiry before payment was sent; `broadcasted`/`source_detected` no longer expire and can continue settling. Only exact terminal `expired`/`cancelled`/`failed` with settlement `none` and no source transaction, exchange transaction, settlement object/hash/amount, or prior local settlement reservation can release an ordinary reset blocker. Contradictory/unknown states remain unresolved. No provider cancellation mutation is added.

The wire model retains presence of `txHash`, `exchangeTransactionId`, `settledAmount` and settlement evidence as a boolean for this decision; the settings page displays safe evidence summaries, not payer capabilities or raw provider errors. [Reset recovery](../README.md#fireblocks-flow-configuration) can explicitly retire aged unresolved attempts to manual accounting without claiming no money moved. Dynamic explicitly warns that late deposits after terminal expiry/cancellation may still reach the destination without being recorded by the flow or notifying a webhook. Automatic terminal reconciliation cannot rule out such later deposits. No credentialed tenant read was available to establish which authenticated API state the operator's particular Console “abandoned” items have; that mapping remains an operator/provider verification item, not an invented state alias.

The broader OpenAPI vocabulary is not silently treated as success. Local accounting requires exact,
case-sensitive `executionState == source_confirmed`, `settlementState == completed`, and
`riskState == cleared`. All missing, differently cased, ambiguous, or new states fail closed.
The store allowlist must additionally include `cleared`; it can restrict, **never widen**, this policy.
The old default `approved` is not a documented Dynamic risk state. Existing stores must explicitly
change it to `cleared`; there is no automatic policy migration or silent reauthorization of old flows.

**Important:** `cleared` is not synonymous with screened. Dynamic sets it without screening the funder
for exchange and deposit-address sources. `unknown` may proceed at Dynamic but cannot receive local
invoice credit. A merchant requiring screening for every payer needs a separate compliance decision;
UI payment-method filtering is not an API enforcement boundary.

## Settlement evidence → accounting

`DynamicFlowResponse` is the v0 wire model; `FlowSnapshot` is an internal normalization model. Delivered-profile rejection names each failing field (chain family, chain ID, token address, symbol, decimals, recipient) and distinguishes missing from mismatched evidence without echoing raw values. See the [current optional-metadata/USD correction](base-sepolia.md#optional-metadata-and-usd-quote-accounting-correction). The actual completed staging server GET has not been supplied here; the reported normalized missing metadata plus authoritative optional-field contract justify the narrowly bound derivation, but reconstructed fixtures are not real tenant captures or verified staging accounting. Keep existing attempts/configuration intact for normal polling recovery and verify their server amount/quote and final invoice state after deployment.

| Authoritative field | Validation/accounting use |
| - | - |
| Authenticated environment path + `id` | Immutable attempt environment/Flow binding; the documented read does not contain `environmentId` |
| `mode`, `memo.invoiceId`, `memo.paymentAttemptId` | Require payment mode and exact stored invoice/attempt correlation |
| `settlementConfig`, `destinationConfig` | Compare with immutable creation JSON; exactly one USDC destination on the attempt's original fixed profile |
| `settlementState` + `executionState` + `riskState` | Require completed / source_confirmed / cleared before reservation |
| `settlement.amount` | **Integer smallest units**, not decimal USDC. Normalize `25000000` → `25` USDC exactly with six decimals; retain atomic string |
| `settlement.toToken`, `settlement.toTokenInfo.symbol/decimals` | Original profile token: live mint `EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v` or Base Sepolia contract `0x036CbD53842c5426634e7929541eC2318f3dCF7e`; `USDC`, six decimals |
| `toChainName`, `settlement.toChainId` | Require original profile `SOL` / `101` (live) or `EVM` / `84532` (test); never infer delivery network from the payer's source |
| `settlement.toAddress` | Exact original merchant destination, not a quote or browser-supplied value |
| `settlementTxHash` | Delivery transaction identity reserved/idempotently recorded; **never `txHash`**, which identifies source funding |
| `settlement.completedAt` | Optional provider completion timestamp; existing receipt-time fallback remains distinct |
| `settlement.amountUsd`, requested `amount`, `quote.toAmount` | Not settlement token evidence; never substitute for absent delivered amount |

Amount, token metadata, and settlement hash can be absent even for a completed flow. Missing delivered amount or transaction still fails closed: the RPC verifier never discovers a payment by amount/time or replaces missing Flow binding. Only for exact delivered EVM/84532/canonical Circle test-USDC can absent symbol/decimals be derived as USDC/6; provided contradictions still fail. Unknown execution or risk states cannot credit funds. Live Solana now additionally requires the [independent finalized receipt gate](../README.md#independent-solana-receipt-verification) and durable installation-wide signature claim before reservation/insertion/recovery. Fixed 1:1 USDC/USD accounting remains unchanged. Base Sepolia USD requests instead use the authenticated immutable USD amount and version-matched quote, never numeric token/USD equality or an estimated USD value. Payment rows credit original USD while details/reservations preserve actual USDC and `CreditedUsd`; the invoice prompt and immutable attempt must still belong to the same profile.

Dynamic describes `completed` as delivered and ready for fulfillment. The inspected documentation
does **not** specify an independently verified destination finality guarantee. For live Solana, it does not specify a commitment level, minimum confirmation count, fork/reorg guarantee, or finalized slot. `confirmations` on the flow is not documented as destination finality. The plugin now requires a separate host-trusted RPC's mainnet genesis identity, finalized signature status and finalized transaction receipt; it does not infer finality from these provider fields. The supported read-only receipt design and upgrade restrictions are documented in the [upgrade guide](flow-upgrade.md#independent-receipt-verification-upgrade). Synthetic fixtures do not establish actual tenant transfer/fee shapes, exact timestamp guarantees, or real-value readiness.

The offline live-profile under/overpayment tests now inject synthetic independent RPC receipts; the older HTTP fake alone cannot authorize credit. These remain defensive accounting tests, not claims that Dynamic
payment mode accepts short payments: the guide says short `payment` flows do not settle, whereas
`deposit` mode can settle short. No deposit mode support is added here. Base Sepolia USD completion now additionally binds the server's immutable amount/currency and current quote version; actual delivered atomic tokens must meet its positive `toAmount`. Quote asset labels can be absent because there is exactly one fixed configured and independently verified delivered asset; supplied chain/token/metadata contradictions are rejected. Missing/stale quote or true underdelivery remains unaccounted. Requested USD is credited in USD, separately from delivered USDC; no `amountUsd` estimate is parsed for credit.

## Remaining provider questions / real-value acceptance prerequisites

These questions do not block implementation, review or delivery of the non-release Base Sepolia staging package. Before tagging/publishing 0.1.3 the operator must complete the [hosted same-token testnet payment gate](base-sepolia.md#install-and-operator-owned-release-gate); production acceptance additionally requires the evidence below.

1. Confirm deployed tenant schema against the documented v0/OpenAPI differences above; obtain a
   non-payment hosted-link response and authenticated initiated-flow read with a scoped test token.
   Do not attach a source, request a quote or send funds during contract verification.
2. Obtain provider-generated signed execution/risk/settlement **test** deliveries, verify raw-byte HMAC,
   and confirm event-ID stability on retries. The checked-in events are documentation examples only.
3. Confirm actual Solana destination signatures, routed outer/inner/ATA metadata (including v0 lookups and v1 static-key/config structure) and same-address principal/fee separation. Exact Flow-reported settlements are allowed with immutable fee config; additional fees require the narrow split pattern in the canonical receipt reference, never a feeUsd inference or assumed collection. Provider finality labels remain untrusted for credit; absent settlement hash, amount, metadata or `toChainName` stays unaccounted. Configure and review the independent trusted RPC path rather than inventing missing provider evidence.
4. Confirm source restrictions/compliance obligations for unscreened exchange/deposit-address funding.
5. Confirm the intended production region/endpoint, enterprise entitlement, CORS origins, token scope,
   webhook secret delivery/rotation, and tenant-specific screening policy with the provider.

### Follow-up end-to-end checklist — unscheduled, separate approval required

- [ ] Resolve the five questions above and retain sanitized tenant evidence; review finality policy.
- [ ] Obtain explicit approval for a separate real-value acceptance ticket, amount ceiling, payer,
      merchant address ownership, network, costs, and stop conditions. Do not schedule it implicitly.
- [ ] Use a disposable compatible BTCPay instance with migrations/backups and isolated credentials;
      enable Flow in the approved environment and configure v0 endpoint, `flow.write`, registered
      hosted CORS origin, USDC/Solana `SOL`/`101` destination and `cleared` risk policy.
- [ ] Register the HTTPS webhook and three event names; confirm secret storage and redacted diagnostics.
- [ ] Check the fixed USD invoice, USDC/USD accounting policy, lifetime, memo and immutable binding.
- [ ] Only in the approved later ticket: perform the bounded payment, inspect delivery evidence and
      finality, reconcile to one BTCPay payment, confirm invoice status and amount, duplicate-event
      idempotence and missed-event recovery. Record differences from documentation.
- [ ] Disable acceptance credentials/endpoints and record residual risks and human sign-off afterward.
