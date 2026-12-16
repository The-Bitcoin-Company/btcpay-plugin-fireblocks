# 0.1.6 / v0.1.6 — BTCPay Server 2.5.0

## Minimal-safe design

This standalone compatibility release addresses [#40](https://github.com/The-Bitcoin-Company/btcpay-plugin-fireblocks/issues/40), not a new feature or activation interface. It follows [#34 / PR #39](https://github.com/The-Bitcoin-Company/btcpay-plugin-fireblocks/pull/39) and retains the existing [wallet design](solana-server-wallet.md) and [sweep design](manual-solana-sweeps.md). The host source pin is BTCPay v2.5.0 `95bc38a49989f27b350713f3b170a581c71c7285`.

Use SDK **10.0.405**, with .NET/ASP.NET Core **10.0.16**, and NBXplorer **2.6.24**. Both the gitlink and flake host input must refer to that exact upstream source. The declared host range is **`>=2.5.0 && <2.6.0`**: admit 2.5.x patch/security updates without requiring a plugin release for every patch, while retaining a next-minor compatibility boundary. Build and isolated-host runtime evidence is specifically for **2.5.0**; tests accepting later patch numbers validate the dependency policy, not runtime compatibility of each patch. 2.4.x operators must remain on **0.1.5** until upgrading BTCPay; 0.1.6 does not claim backward compatibility. Upgrade the host for its security fixes rather than widening an old plugin's dependency check manually.

The cumulative operator interface remains the [canonical configuration reference](../README.md#fireblocks-flow-configuration), including its linked optional wallet and manual sweep sections. No new environment variables, store settings, migrations, activation switches or spending automation. Fresh installs have checkout disabled and no signer. Standard address-only activation requires the existing receiving address, environment, server token and independent webhook secret. The optional helper remains separately installed and credential-free probing must work; wallet ownership/proof and explicit manual review/confirmation remain independent spending gates. Never supply live inputs to acceptance fixtures.

Complexity budget: reuse the existing build, package verifier and disposable host fixtures; only compatibility pins, bounded parser tests and demonstrated API/Razor repairs. A focused Nix SDK pin is permitted because the pinned nixpkgs SDK predates 10.0.405; reuse nixpkgs' SDK builder with Microsoft's hash-pinned Linux binaries, without introducing a configuration framework. Maintainers should remove this exception once nixpkgs supplies the exact SDK. Do not expand into provider, signing or sweep feature work.

## Release notes

- Rebuild 0.1.6 for BTCPay Server 2.5.0 and its security update; update the reproducible build and local harness together. Admit the 2.5.x patch line and reject hosts below 2.5.0 or at/above 2.6.0.
- Preserve existing store configuration, Flow settlement profiles, wallet recovery and manual-sweep safeguards. No migration moves funds or implicitly activates checkout/signing.
- Install only one plugin copy and use the matching optional signer image. Follow the [upgrade guide](flow-upgrade.md), back up the host database/data directory and recovery material, and reconcile outgoing signatures before any independent signing-host migration.
- No tag or release publication is part of this PR. Existing provider real-value acceptance and finalized exactly-one devnet transfer gates remain operator-owned; fixture checks are not live-provider or live-chain evidence.

## Fresh-environment evidence

The release candidate was built against the exact upstream revision above. There were no API or Razor compilation repairs: the existing payment integration compiled against 2.5.0 unchanged, then the following installed-host checks were executed. Compilation alone is not the runtime evidence.

Executed on Linux x64 with SDK 10.0.405, .NET/ASP.NET Core 10.0.16 and Node 24.22.3:

```sh
nix develop --command bash scripts/ci.sh
nix flake check --print-build-logs
nix build --out-link artifacts/nix-package
nix develop --command bash scripts/test-reset-ui.sh
nix develop --command bash scripts/test-usd-settlement.sh
nix develop --command bash scripts/test-reset-ui.sh --package-directory artifacts/nix-package/share/btcpayserver/Plugins/BTCPayServer.Plugins.Fireblocks
nix develop --command bash scripts/test-reset-ui.sh --usd-settlement --package-directory artifacts/nix-package/share/btcpayserver/Plugins/BTCPayServer.Plugins.Fireblocks
(cd wallet-signer && npm ci --ignore-scripts --no-audit --no-fund && npm test)
docker build -t fireblocks-wallet-host:0.1.6 wallet-signer
printf '%s' '{"operation":"probe"}' | docker run --rm --network none -i --entrypoint node fireblocks-wallet-host:0.1.6 --tls-min-v1.3 /opt/btcpay-fireblocks-wallet/signer.mjs
nix develop --command bash scripts/test-reset-ui.sh --wallet
docker compose -f dev/docker-compose.yml config --quiet
```

All commands passed. The CI gate ran **323 plugin tests**, Python helper/package regressions, the Release build and the upstream PluginPacker. Both package formats have nonempty required views/SVG, plugin metadata 0.1.6 and no host assemblies. Archive metadata declares the bounded range; archive checksums pass. The Nix NuGet lock was regenerated using `nix build .#fetch-deps --out-link artifacts/fetch-deps && ./artifacts/fetch-deps nix/deps.json`. SDK hashes come from Microsoft's 10.0.16 release metadata; the flake host lock and gitlink are checked for agreement by CI.

The host launcher now defaults to extracting the built **.btcpay archive**, not testing a loose publish tree; `--package-directory` tests the Nix output. Each launch creates a new socket-only PostgreSQL database and temporary HOME/config/state. Native host launches use a cleared environment plus PATH and these temporary directories; only the documented local-fake opt-in is supplied for mock provider HTTP. The wallet image receives no inherited feature environment and replaces only the helper entry point with the no-network fixture. All hosts bind loopback, use regtest with no chain backend and are removed after the exercise.

Observed default/standard activation and safety outcomes:

- Both package formats: actual BTCPay 2.5.0 plugin discovery/startup; an unconfigured store has checkout disabled and no active signer; settings render and ordinary address-only Save works with fixture inputs from the [canonical interface](../README.md#fireblocks-flow-configuration). No additional production setting is required.
- Both package formats: real cookie-authenticated settings forms, persistence/reload, cross-store settings/wallet/sweep denial and missing-antiforgery rejection. Network-reset acknowledgements, immutable setup binding, preserved unrelated-store settings and unresolved/manual history were exercised.
- Both package formats: HTTP 200 checkout with the installed Fireblocks Razor template and hosted-link control; `/Resources/fireblocks.svg` returns HTTP 200 and `image/svg+xml`. This is server rendering, not Vue execution or visual/browser acceptance.
- Both package formats: mocked authenticated webhooks and scheduled reads settle the same real host invoice exactly once; duplicate notifications and bogus webhook estimates do not duplicate credit. Wrong recipient/network/contract, contradictory asset metadata and one-atomic-unit underdelivery do not credit. USD accounting retains the original atomic USDC evidence. The coexisting Solana profile is unchanged.
- Optional image: both installed runtimes are 10.0.16; the real locked native SDK probe returns `true` with `--network none`. All **10 Node tests** pass without provider credentials. The separate installed-host wallet exercise verifies encrypted download/activation/restore, error redaction, separate recipient save, exact review including rent, explicit confirmation, duplicate confirmation, pending tracking and clear/reset guards using mock signer/chain results only. No live signing or transfers were performed.
- Existing `FireblocksStoreConfigTests`, `BaseSepoliaConfigurationTests`, `FlowConfigurationTests`, `StoreWalletTests` and `SolanaSweepTests` cover unset/invalid required inputs, unsafe endpoint/profile combinations, blank-secret updates, legacy serialization, ownership, insufficient balances/fees, review expiry and restart/lost-response recovery. This release adds no budgets or reset/replenishment interface; those checks are not applicable. Existing spending gates are unchanged.

### Remaining gates and limitations

- No live credentials/provider calls, real payments, signing or sweeps. The earlier Dynamic fresh-install recovery, tenant/finality contract and finalized exactly-one devnet transfer gates remain pending. Do not equate mocked host success with real-value/provider acceptance.
- No visual browser/JavaScript/light-dark-theme check, actual plugin-upload/restart through the administration UI, full NBXplorer 2.6.24/Bitcoin regtest stack exercise, or upgrade of a populated 2.4.7 host database. NBXplorer 2.6.24 is pinned in the harness; node-free fixtures do not verify its chain integration. Back up and test the operator's database upgrade separately.
- Linux arm64 SDK hashes and package definitions are provided, but no arm64 build/runtime or native signer check was executed.
- Upstream `BTCPayServer.Common` transitively restores `Microsoft.AspNetCore.Mvc.NewtonsoftJson` 10.0.15 through `NBXplorer.Client` 5.0.13, producing NU1903 (GHSA-ffhp-5cmr-mj35) during restore/packer build. The actual 2.5.0 host resolves **10.0.16**, and the plugin bundles neither that package nor host assemblies. This PR does not patch upstream source or suppress its warning. Upstream nullable/obsolete/unused-variable build warnings are also unchanged.

Leave the PR for human review; no tag, release publication or deployment is authorized by this evidence.
