# Live Flow quote peg and merchant fee pilot

**Current receipt-verification restriction:** all live attempts whose immutable request contains `feeConfig` are now held without credit as `MerchantFeeAttributionUnsupported`. A single net ATA transfer cannot independently distinguish principal from an opted-in same-address fee. Fee settings, peg and request creation are unchanged, but do not enable this pilot for fulfillment until a future explicit principal/fee evidence contract is implemented. No assumed fee subtraction, route-label exemption or fallback request is permitted. Old links are retained, never rewritten/reissued; turning fees off applies only to future links. Verified principal is unknown, not zero. See the [receipt gate](../README.md#independent-solana-receipt-verification) and [upgrade impact](flow-upgrade.md#independent-receipt-verification-upgrade). The #42 design and test evidence below describe the earlier request-generation pilot, not authorization to bypass this new gate.

## Minimal-safe design

Issue [#42](https://github.com/The-Bitcoin-Company/btcpay-plugin-fireblocks/issues/42) extends the existing hosted Flow feature, not wallet spending. Related foundations inspected: [#30](https://github.com/The-Bitcoin-Company/btcpay-plugin-fireblocks/issues/30) / PR #33 (address-only destinations), [#31](https://github.com/The-Bitcoin-Company/btcpay-plugin-fireblocks/issues/31) / PR #36 (fixed profiles and immutable quote verification), [#32](https://github.com/The-Bitcoin-Company/btcpay-plugin-fireblocks/issues/32) / PR #37 (optional wallet address selection), and PR #39 (independent manual sweeps). Source baseline: `bbfbc18ec79a48553982a882ab41e6dd0ef8a73d`; underlying changes `ab3b20b`, `5ac342d`, `8b723db`, `2a7a521`.

The cumulative operator interface remains the [canonical configuration reference](../README.md#fireblocks-flow-configuration): store-owned network, Flow credentials, one validated receiving address (ordinary or explicitly copied from an active hosted wallet), risk policy and expiry. Wallet recovery and confirmed manual sweeps remain optional, separate operations. This change adds only a default-off merchant fee opt-in and integer pilot rate. The quote peg derives from the existing live profile; no extra peg toggle, environment variable, recipient override, slippage control, or configuration framework is needed.

Safe default: existing and new stores collect no merchant fee. New live USD → Solana USDC requests use `pegStablecoins: true`; invoice due, swap availability, rates, fees and delivered-token accounting are unchanged. Standard activation is the explicit checkbox plus Save at 20 bps in the existing store-admin form, as defined in the canonical reference. Fee destination is the exact validated destination already used by that attempt. Base Sepolia excludes both fields; attempting to enable its fee is rejected server-side.

Complexity budget: reuse the existing settings object, authorized/antiforgery form, common validator, request factory, client serializer and immutable attempt journal. Two scalar settings and two small wire objects suffice. No new service, migration, worker, arbitrary recipient or fallback/retry path. The separate opt-in is justified because merely upgrading or editing unrelated settings must not authorize payer charges. Changing a rate is not consent to spending, wallet activation, production access, claiming or deployment. Existing independent signing/transfer/reset gates remain unchanged. No budgets or replenishment semantics are introduced.

The request snapshot fixes the peg, rate and recipient before provider I/O. Existing links (including legacy JSON without either field) are reused unchanged, regardless of subsequent settings. A provider rejection surfaces normally; there is no retry that strips unsupported settings. A separate merchant fee is never inserted as an invoice payment or added to delivered USDC evidence.

## Provider contract and limits

Inspected public [API guide](https://www.dynamic.xyz/docs/flow/api), [fees API](https://www.dynamic.xyz/docs/flow/fees), [route limitations](https://www.dynamic.xyz/docs/flow/adding-your-own-fee) and [OpenAPI](https://app.dynamic.xyz/api-docs/public-api.yaml): `FlowPaymentLinkCreateRequest` composes `FlowCreateRequest`, whose optional `pegStablecoins` is boolean and `feeConfig.recipients[].percentage` is a JSON number, a fraction of source amount. Thus 20 / 10000 = `0.002`, not `0.2` or `20`.

Direct wallet transfers and exchange payments do not carry the added fee. Swaps and deposit-address routes may carry it, but provider/chain support varies; even Solana-to-Solana deposit-address payments may carry none. Solana recipients receive supported fees on chain; this pilot adds no EVM recipient, balance claiming, sweep or treasury functionality. A peg or fee is not a guarantee of net delivery, fee collection, finality or fulfillment. Small shortfalls have disrupted fulfillment; market valuation is a hypothesis, not a confirmed cause. Short settlements remain short under existing exact accounting, with no tolerance, rounding or fee-to-principal substitution.

## Activation and rollback

Use only the [canonical activation instructions](../README.md#merchant-fee-pilot). Off or zero removes `feeConfig` from **future** attempts, not existing links. The peg remains derived for future live links; reverting it requires reverting the code, not an undocumented setting. Retain old attempts and evidence; never recreate an in-flight link just to change its fee. No release, live provider call, funds or deployment is authorized by this document.

## Operator-owned tenant validation matrix — pending

Before rollout, use a separately authorized bounded tenant exercise and retain sanitized evidence. No tenant acceptance is claimed by mocked tests. Run each row with fee off and 20 bps, for both an ordinary configured address and an active hosted-wallet address explicitly saved as the store destination.

| Payer route | Small amount (e.g. USD 2) | Large amount (operator-approved ceiling) | Expected boundary |
| --- | --- | --- | --- |
| Direct Solana USDC wallet transfer | Pending | Pending | No added merchant fee |
| Wallet swap / cross-chain conversion | Pending | Pending | Fee only if provider supports Solana recipient |
| Deposit address, same-token and converted | Pending | Pending | Route-dependent; Solana-to-Solana may carry none |
| Exchange payment | Pending | Pending | No added merchant fee |

For every cell confirm: tenant accepts the **same address** for settlement and fee; hosted payer UI clearly shows applicable charges before consent; fixed requested USD and target principal remain unchanged; authenticated delivered USDC evidence excludes a separately identifiable fee; fee transfer can be distinguished from principal even when sent to the same address; webhook repetition/polling credits principal exactly once. Compare requested amount, provider target, exact atomic principal, actual fee and total payer costs separately. If principal/fee separation cannot be established, stop rollout rather than assuming fee-inclusive evidence is principal. Also verify rejection does not trigger a no-fee fallback, Base Sepolia keeps its existing quote verification, unrelated stores remain off, and disabling affects only new links. Record unsupported routes and unknowns, not guaranteed collection.

## Fresh-environment evidence

Credential-free tests are the safe activation substitute: fresh temporary HOME/config/state, no feature environment variables, synthetic credentials and in-memory provider transport/database only. On implementation revision `110ce09f9361e423aeab891fc03d3c3a708d0f4e`, the following executed after the normal Release build:

```bash
nix develop --command bash -c 'fresh=$(mktemp -d); trap "rm -rf \"$fresh\"" EXIT; mkdir -p "$fresh/home" "$fresh/config" "$fresh/state"; env -i PATH="$PATH" HOME="$fresh/home" XDG_CONFIG_HOME="$fresh/config" XDG_STATE_HOME="$fresh/state" DOTNET_ROOT="${DOTNET_ROOT:-}" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 dotnet test tests/BTCPayServer.Plugins.Fireblocks.Tests -c Release --no-build --no-restore --filter "FullyQualifiedName~FlowMerchantFeeTests|FullyQualifiedName~FlowPaymentRequestFactoryTests|FullyQualifiedName~BaseSepoliaConfigurationTests|FullyQualifiedName~ActivatedWalletAddressOnlyBecomesFeeRecipient"'
```

Observed: **48 passed, 0 failed, 0 skipped**. Fresh/default and legacy settings stayed off; explicit 20 bps produced numeric `0.002` without changing USD due; both destination sources used the saved receiving address. Zero/off, invalid/fractional/overflow input (including ambiguous case-variant duplicate API fields), forbidden testnet enabling, tenant isolation, immutable legacy/in-flight links and provider rejection without fallback were exercised. `env -i` supplied only the pinned runtime/PATH, temporary HOME/config/state and CLI telemetry/display options; there are no feature variables to clear or additional activation inputs. No external provider calls, signing transactions or funds were used. A temporary-HOME workload-verification notice did not affect test execution. This is safe functional evidence, not an authenticated browser or tenant test.

The CI script also passed: **361 plugin tests**, helper tests, Release build and installable package verification. Wallet SDK tests: **10 passed**; `nix flake check --print-build-logs` passed on the current system (not an all-architectures claim). Existing upstream dependency/compiler warnings remain unchanged. Real tenant creation, payer presentation and same-address principal/fee distinction remain operator-owned checks above; credentials and paid operations make executing those checks inappropriate in this task.
