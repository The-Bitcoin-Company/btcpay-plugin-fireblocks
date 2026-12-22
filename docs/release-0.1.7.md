# 0.1.7 / v0.1.7 — live Flow quote peg and optional merchant fee

## Minimal-safe design

This version packages [#42 / PR #43](https://github.com/The-Bitcoin-Company/btcpay-plugin-fireblocks/pull/43). The version-only follow-up aligns the plugin assembly, Nix package, metadata test and current operator documentation; it adds no wider feature, settings, dependencies, migrations or activation interface. The [existing minimal-safe design](flow-quote-fee.md#minimal-safe-design) and [canonical configuration reference](../README.md#fireblocks-flow-configuration) remain authoritative. Existing payment, wallet, spending, production-access and reset safeguards remain independent and unchanged.

## Release notes

- New live USD → Solana USDC hosted links use `pegStablecoins: true`, without changing invoice due, swap availability, quote slippage, BTCPay rates/fees or exact delivered-principal accounting.
- The per-store merchant fee remains **off by default** for existing and new stores. Explicitly enable 1–20 integer bps, preset **20 bps (0.2%)**, only after completing the tenant checks. The recipient is the same validated settlement destination; zero/off disables fees for future links. Follow the [activation and rollback instructions](../README.md#merchant-fee-pilot).
- Existing/legacy links and immutable attempts retain their original settings. Base Sepolia omits both new fields and keeps its existing quote verification. No settings-stripping retry, principal tolerance, fee claiming or sweep change is introduced.
- Keep the existing **BTCPay Server `>=2.5.0 && <2.6.0`** compatibility range and pinned **2.5.0** build target, SDK **10.0.405**, .NET/ASP.NET Core **10.0.16**, and NBXplorer **2.6.24**. BTCPay 2.4.x operators must remain on plugin 0.1.5 until upgrading their host.
- Install only one plugin copy and use a matching optional signer image. Back up the host database/data directory and recovery material; follow the [upgrade guide](flow-upgrade.md). No migration moves funds or implicitly activates checkout, a signer or spending.

## Validation and remaining gates

Validation for the version bump uses the existing credential-free CI/package checks and isolated activation tests; no new activation controls require a separate fresh-environment setup. The prior [fresh-environment feature evidence](flow-quote-fee.md#fresh-environment-evidence) records the exact default and opt-in test command and synthetic inputs.

Executed for the 0.1.7 candidate:

- `nix develop --command bash scripts/ci.sh`: **361 plugin tests** and **15 helper tests** passed, along with Release build and installable archive/metadata/checksum verification. The package directory and metadata identify **0.1.7**.
- `nix flake check --print-build-logs`: passed on **x86_64-linux**, including the package/project version agreement check. No arm64 execution is claimed.
- `nix develop --command dotnet test tests/BTCPayServer.Plugins.Fireblocks.Tests -c Release --no-restore --filter 'FullyQualifiedName~PluginTests'`: **12 passed**, including the assembly-derived 0.1.7 version assertion and unchanged host compatibility range.
- Repeated the [cleared-environment activation command](flow-quote-fee.md#fresh-environment-evidence), appending `|FullyQualifiedName~PluginTests` to its filter: **60 passed** with temporary HOME/config/state, synthetic credentials only, and no provider calls. Both default-off and standard opt-in behavior remain covered. Existing upstream dependency/compiler warnings and the temporary-HOME workload-verification notice remain unchanged.

The [0.1.6 isolated-host checks](release-0.1.6.md#fresh-environment-evidence) remain historical evidence, not an installed-host or browser test of 0.1.7. Before rollout, complete the [tenant validation matrix](flow-quote-fee.md#operator-owned-tenant-validation-matrix--pending): same-address fee acceptance, payer-visible costs, unchanged principal target and distinguishable principal/fee evidence. Also perform the settings-page browser smoke check. Stop rollout if principal and fee cannot be distinguished. Direct wallet transfers and exchange payments do not carry the added fee; provider and route support varies. Neither fee collection nor net delivery is guaranteed, and the reported shortfall cause remains unconfirmed.

Existing wallet-recovery, finality and devnet-sweep acceptance gates remain pending where documented. No live credentials/provider calls, funds, deployments, tag or release publication are authorized by this version bump. Leave the PR for human review.
