# Manual Solana USDC sweeps (0.1.5)

## Minimal-safe design

[#34](https://github.com/The-Bitcoin-Company/btcpay-plugin-fireblocks/issues/34) extends [#32 / PR #37](https://github.com/The-Bitcoin-Company/btcpay-plugin-fireblocks/pull/37), after [#30 / PR #33](https://github.com/The-Bitcoin-Company/btcpay-plugin-fireblocks/pull/33) and [#31 / PR #36](https://github.com/The-Bitcoin-Company/btcpay-plugin-fireblocks/pull/36). Inspected baseline `41522eb`, the three issue contracts/comments, [wallet design](solana-server-wallet.md), [network design](base-sepolia.md), configuration code and the [canonical configuration reference](../README.md#fireblocks-flow-configuration).

Cumulative interface: address-only Flow remains the default; Base Sepolia remains checkout-only. Optional wallet activation still needs the recovery package, passphrase, dedicated wallet token and environment, with off-chain proof. No environment variables or automation settings are added. An owning Solana mainnet store with an active, readable signer may explicitly save one separate sweep recipient, review a six-decimal USDC amount, then confirm that review. Saving never spends or redirects checkout. Production fixes the RPC cluster, mint and decimals; devnet exists only in a separate integration harness, not a store setting.

Independent gates: store-settings permission and antiforgery; store ownership via encrypted binding, never a pasted Flow address; immutable mainnet/official-USDC policy; explicit manual review/confirmation with expiry and signer/recipient generation binding; fresh balance/fee checks on confirmation. Pooled balance may include other stores' receipts. Checkout and invoice/payment accounting are unaffected. No scheduling, swaps, bridge, EVM signing, Core/Vault access or fueling.

Reuse store-settings persistence, Data Protection, existing PostgreSQL advisory store/wallet admission, optional native helper and host authorization. A bounded current recipient/review record is configuration, erased on clear/reset. A separate durable sweep journal retains signed bytes, original signature and outcome; reset preserves it. Before any broadcast, commit the signed identity. Duplicate confirmation returns its journal record; uncertain RPC results remain pending. Only finalized signature evidence is terminal. Reconciliation may rebroadcast the identical signed bytes, never replace/re-sign them; an expired unknown signature stays unresolved (conservative availability tradeoff). Unresolved records block new sweeps, clear, reset and reassignment of the wallet across restart. A terminal record alone does not block reset.

Complexity budget: one execution service independent of Razor/controller, a small helper RPC/transaction module and existing settings persistence, no additional daemon or generic transfer framework. A future explicitly opted-in scheduler must use the same execution entry point and validations/locks/journal; no scheduler is implemented. Keeping the signed transaction for exact-byte replay is an intentional exception to minimizing stored public transaction material; it contains no secret shares. Owner: plugin maintainers; revisit journal storage/pagination if operational history volume warrants a dedicated table. No new runtime controls or hidden activation inputs.

## Activation and release

Follow the [canonical configuration reference](../README.md#manual-solana-usdc-sweeps). Install the matching optional signer and plugin. No transfer occurs on install, restore, saving a recipient or opening/reviewing a sweep. Only manual Confirm authorizes a submission. Retain recovery material before clear/reset. Do not tag `v0.1.5` until human merge/release approval and the isolated devnet acceptance evidence are complete.

## Fresh-environment evidence

Implementation validation and isolated devnet results will be recorded here before publication. Credential-free fixtures are not live-chain evidence.
