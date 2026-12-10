# Base Sepolia staging checkout (0.1.3)

## Minimal-safe design

Implements [#31](https://github.com/The-Bitcoin-Company/btcpay-plugin-fireblocks/issues/31), following address-only Flow [#30](https://github.com/The-Bitcoin-Company/btcpay-plugin-fireblocks/issues/30) / [PR #33](https://github.com/The-Bitcoin-Company/btcpay-plugin-fireblocks/pull/33). Inspected baseline `a724af9` and earlier Core/sweep implementation at `ee91351`. The cumulative interface is the [canonical configuration reference](../README.md#fireblocks-flow-configuration), not a wallet feature. Existing settings remain Solana mainnet USDC. One boolean selects a fixed Base Sepolia profile; no freeform chains/contracts, remembered profiles, new environment variables, or wallet activation controls.

Fresh stores have no usable configuration. Standard activation: choose the network in Fireblocks Flow settings, supply the existing required Flow inputs and an ordinary receiving address, then Save with checkout enabled. A configured store cannot change network through an ordinary UI/API save or by deleting and recreating the payment method. Use the explicitly confirmed reset, preferably on a separate staging store/instance. Reset disables checkout and clears local plugin configuration; a new setup generation invalidates stale requests. It never submits transfers or deletes provider wallets. Existing history is retained, including inert legacy sweep records without their automation settings.

Safety boundaries: authenticated settlement, cleared risk, and exact immutable chain/token/destination/amount bindings gate payment credit independently of checkout enablement. Test mode disables swaps. Reset is denied for Creating, Uncertain or Created attempts and unresolved legacy transfers. A database-backed store lock serializes reset, configuration writes and creation admission across processes. Old plugin replicas must be stopped before upgrade; removed legacy transfer code is never reintroduced. Production HTTPS/SSRF rules and secret redaction remain unchanged. The reset warning requires recovery material before destroying any local signing access; wallet provisioning/recovery/signing are not implemented.

Complexity budget: reuse the existing settings object, request snapshot, reconciliation and checkout UI. Add only a fixed profile helper and a store reset/admission guard; no parallel configuration framework. Retain the legacy destination property's storage name for upgrade compatibility, using a network-neutral UI label. No exceptions or additional paid operations.

Provider fixtures: [supported chains](https://www.dynamic.xyz/docs/flow/supported-chains#testnets) and [API guide](https://www.dynamic.xyz/docs/flow/api#testnets) specify EVM, chain `84532`, Circle USDC `0x036CbD53842c5426634e7929541eC2318f3dCF7e`, six decimals, and top-level `disableSwaps: true`.

## Fresh-environment evidence

The safe activation exercise uses documented fixtures, not a live tenant. Prerequisites: the pinned .NET SDK, restored dependencies and PostgreSQL server tools (`initdb`, `pg_ctl`; included in `nix develop`, available on the CI runner). Tests start a disposable Unix-socket-only database, with no external service or funds.

Executed after `nix develop --command bash scripts/ci.sh`:

```bash
nix develop --command bash -c 'scratch=$(mktemp -d); trap "rm -rf \"$scratch\"" EXIT; env -u FIREBLOCKS_ENABLE_LOCAL_FLOW_FAKE HOME="$scratch" XDG_CONFIG_HOME="$scratch/config" XDG_STATE_HOME="$scratch/state" dotnet test tests/BTCPayServer.Plugins.Fireblocks.Tests -c Release --no-build --no-restore'
```

Observed: 162 tests passed, zero failures/skips. Default inputs are `TestData.Config()` / existing serialized settings without the testnet field; standard opt-in adds only `UseBaseSepoliaTestnet=true` and ordinary EVM receiving address `0x1111111111111111111111111111111111111111`. API tokens/signing secrets are fixture-only. `BaseSepoliaConfigurationTests` exercises both request profiles, default upgrade, invalid addresses, forbidden network edits, server-owned generation and redaction. `StoreResetTests` uses independent real PostgreSQL connections to verify reset admission serialization, outstanding attempts, cancellation, both reset directions, secret clearing, other-store isolation and retained transaction history. `FlowReconciliationServiceTests` covers signed webhooks, documented provider read fixtures and missed-event polling for both profiles, rejecting wrong network/token/destination/amount bindings.

No new feature environment variables or spending budgets exist. Existing local-fake development controls remain in the canonical reference. These tests do not prove hosted testnet availability, real tenant enablement or rendered sidebar alignment; the operator checks those on the staging build before release. LSP reported no diagnostics for touched files; compilation and package checks passed. Dependency advisory warnings originate in the pinned host dependencies and remain visible.

## Install and operator-owned release gate

Download the **fireblocks-plugin** artifact from the PR's Build, test and package check (not a release). Verify `SHA256SUMS`, stop BTCPay, install the `.btcpay` through the normal plugin upload process, and restart on BTCPay 2.4.7. Confirm plugin version 0.1.3. Use a separate staging store/instance and follow the [configuration reference](../README.md#fireblocks-flow-configuration). No server wallet is needed.

Create a USD staging invoice and open hosted checkout. Fund a payer wallet with **Base Sepolia test USDC** and **Base Sepolia ETH for gas**; select Base Sepolia and that USDC contract, not mainnet Base USDC or native ETH as the payment token. The payer signs, not BTCPay. Verify Dynamic's completed settlement chain, token, amount and recipient against the stored request, and verify BTCPay credited the correct invoice. Exercise signed webhooks and missed-webhook polling recovery.

Record sanitized invoice/attempt IDs, chain/token, settled amount, recipient, transaction hash, completion time and reconciliation outcome. Do not record credentials, webhook signing secrets, payer/session links or tokens. Hosted testnet payment is a **human release gate**, not a prerequisite for implementing or delivering this build. Do not tag/publish `v0.1.3` until the operator explicitly confirms this evidence. Installing a staging artifact is not release approval.
