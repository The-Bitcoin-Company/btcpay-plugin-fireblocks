# BTCPay Server Fireblocks plugin

Creates hosted Fireblocks Flow payment links for BTCPay USD invoices, reconciles Dynamic execution/settlement/risk state, and records profile-bound USDC settlements through BTCPay's payment services (Solana mainnet by default, Base Sepolia only by explicit staging opt-in). Live Solana credit additionally requires an independent finalized on-chain receipt at the original destination. Provider notifications, polling, execution progress and browser returns are not proof of funds.

**Provider verification:** the integration now follows Dynamic's published v0 contract. Tenant interactions
and Solana finality guarantees remain unverified; this is not real-value acceptance. See the
[provider evidence, open questions, and unscheduled acceptance checklist](docs/dynamic-provider-contract.md).

## Address-only Flow setup and upgrades

Flow needs an ordinary receiving address, a Dynamic environment/token and webhook secret — not Core API credentials or vault provisioning. Live Solana also needs a host-admin configured [read-only receipt RPC](#independent-solana-receipt-verification); read the [upgrade impact](docs/flow-upgrade.md#independent-receipt-verification-upgrade) before installation. Solana mainnet USDC is the unchanged default; the opt-in [Base Sepolia staging mode](docs/base-sepolia.md) uses test funds only. Follow the [configuration reference](#fireblocks-flow-configuration). Existing settlement addresses are preserved, including addresses previously copied from vaults. Core setup, vault activation and all vault sweeps have been removed. The [optional Solana server wallet](#optional-solana-server-wallet) adds recovery and signing verification; the owning store can separately opt into [manual USDC sweeps](#manual-solana-usdc-sweeps).

Legacy operators: read the [upgrade and pending-sweep reconciliation guide](docs/flow-upgrade.md) before upgrading. No migration moves funds or removes remote wallets; legacy local transaction references remain in the database.

Current release candidate: **0.1.8** for **BTCPay Server 2.5.x**, targeting **2.5.0**. See the [release notes](docs/release-0.1.8.md) and [prior 0.1.6 isolated-host evidence](docs/release-0.1.6.md). BTCPay 2.4.x operators must use 0.1.5 until upgrading their host.

## Prerequisites

- .NET SDK **10.0.405** (exact version pinned in `global.json`), Git with submodule support.
- Python 3 for package verification and archive normalization.
- NuGet access for restore. Docker with Compose is needed for the local BTCPay/regtest harness
  and for running the CI gate in containers; it is not needed for host-installed .NET unit tests.

## Checkout, build, test

```bash
git clone --recurse-submodules https://github.com/The-Bitcoin-Company/btcpay-plugin-fireblocks.git
cd btcpay-plugin-fireblocks
# Also run after pulling changes to the pinned submodule:
git submodule update --init --recursive
dotnet build
dotnet test
```

`src/BTCPayServer.Plugins.Fireblocks` contains the plugin; `tests/BTCPayServer.Plugins.Fireblocks.Tests`
covers provider contracts, validation, credential redaction, persistence, timeout/error behavior, and checkout. The solution builds the referenced host;
it does not run the host's database/browser integration suites. CI runs the Release build, these same
plugin tests, and the package verifier via `bash scripts/ci.sh`.

## Nix development and package

On Linux with Nix flakes enabled, enter the reproducible development shell:

```bash
nix develop
dotnet --version # 10.0.405
```

The shell provides the pinned .NET SDK, Git, and Python 3. Initialize the BTCPay submodule as above
for normal `dotnet` commands; the plain workflow remains fully supported and does not require Nix.
The development shell does not replace Docker for the optional regtest harness.

Build the plugin package and run the same package build through the flake checks:

```bash
nix build
nix flake check
```

`nix build` does not require an initialized submodule: the flake independently pins the same BTCPay
v2.5.0 source revision. The `result` symlink contains the framework-dependent publish output at
`result/share/btcpayserver/Plugins/BTCPayServer.Plugins.Fireblocks/`, ready to mount or copy into a
BTCPay plugins directory. This is the plugin-directory package intended for future NixOS modules,
not the `.btcpay` release archive produced by `scripts/ci.sh`.

NuGet dependencies are locked in `nix/deps.json`. After changing project or BTCPay dependencies,
regenerate the lock with the package's fetch-deps helper and commit the result:

```bash
nix build .#fetch-deps
./result nix/deps.json
```

`nix/dotnet-sdk.nix` pins SDK 10.0.405 and .NET/ASP.NET Core 10.0.16 using Microsoft's SHA-512 release hashes and the nixpkgs SDK builder. This focused pin is temporary until nixpkgs supplies the exact SDK; only framework-dependent Linux publishing is supported. When upgrading BTCPay, update it together with the host flake input, Git submodule and other compatibility pins described below.

## Upstream and compatibility

Adapted from the [official plugin template](https://github.com/btcpayserver/btcpayserver-plugin-template)
at commit `21fd2d529b94c9ff076f9bf61893d85854d86ba3` (current upstream when bootstrapped),
following the [plugin development docs](https://docs.btcpayserver.org/Developers/plugins/).
Kept its Razor SDK project conventions, `src`/`tests` layout, .NET ignore rules, and debug registration
scripts; removed the sample controller/menu/views and replaced the integration test with focused unit tests.
The solution lists only the plugin and tests to avoid building host projects concurrently with conflicting
`StaticWebAssetsEnabled` properties. Open the host's own solution separately when debugging it.

The current template uses a **ProjectReference to a source submodule, not a BTCPay NuGet package**.
The BTCPay dependency is therefore pinned by the gitlink at `submodules/btcpayserver`:
**v2.5.0**, commit `95bc38a49989f27b350713f3b170a581c71c7285`.
Do not replace this with an unversioned checkout or an invented package reference.
The runtime dependency is `>=2.5.0 && <2.6.0`: 2.5.x patch updates are admitted without requiring another plugin release; 2.4.x and 2.6.0+ are rejected. The build and isolated-host runtime checks use 2.5.0; parser tests of later patch numbers verify admission policy, not runtime compatibility of each patch. Use plugin **0.1.5** on 2.4.x until upgrading BTCPay. No backward compatibility is claimed for 0.1.6 or later.
The deliberate build pairing is **BTCPay v2.5.0 ↔ .NET SDK 10.0.405 / runtime 10.0.16**, matching the SDK image in
that release's `Dockerfile` and its `net10.0` target. `global.json` disables SDK roll-forward.
When upgrading, update the submodule pin, `global.json` (from the new host Dockerfile), dependency
condition, and tests together; validate the packaged plugin on the new host.

## Local BTCPay + regtest harness

From a clean checkout, one command initializes the pinned submodule, builds the Release plugin,
starts BTCPay Server, PostgreSQL, NBXplorer, and Bitcoin Core in regtest, and seeds a store:

```bash
./dev/up.sh
```

Open **http://localhost:14142** and sign in with the development-only credentials
`dev@fireblocks.local` / `DevPassword123!`. The seeded store is **Fireblocks Dev**. These
credentials and the database are local/disposable; never reuse them or this stack for real funds.
Only loopback ports `14142` (BTCPay) and `14143` (the fake hosted Flow page) are published.
Named volumes retain BTCPay, PostgreSQL, NBXplorer, and regtest chain data between restarts.

The build container uses the same **.NET SDK 10.0.405** and **BTCPay v2.5.0** source pin as CI. The harness pairs it with **NBXplorer 2.6.24**.
It publishes to `artifacts/dev-plugin`, which is mounted read-only at
`/datadir/Plugins/BTCPayServer.Plugins.Fireblocks` in the BTCPay container. Confirm startup by
looking for `Running plugin BTCPayServer.Plugins.Fireblocks - 0.1.8` in the logs or by opening
**Server Settings → Plugins**. Seeding configures Fireblocks Flow against the disposable fake provider,
so no real Dynamic environment or credential is needed locally.

### Develop, restart, and inspect

After changing plugin source, rerun `./dev/up.sh`. It rebuilds changed layers, republishes the
plugin, recreates BTCPay so the new assembly loads, and safely reuses the existing admin/store.
Then inspect logs and exercise watch-only regtest BTC checkout. The seeded live-profile HTTP Flow fake no longer admits new links without the independent receipt configuration; use the offline receipt integration fixtures for Flow success/failure checks:

```bash
# Create an invoice through the local Greenfield API and print its checkout URL.
python3 dev/create-invoice.py
# Optional amount/currency (fiat invoices require an available rate source):
python3 dev/create-invoice.py --amount 25 --currency USD

# Inspect plugin loading and application errors.
docker compose -f dev/docker-compose.yml logs -f btcpay
# Inspect the regtest node or database when diagnosing dependencies.
docker compose -f dev/docker-compose.yml logs -f bitcoind postgres nbxplorer
```

Open the printed checkout URL, or sign in and use **Stores → Fireblocks Dev → Invoices → Create
Invoice**. BTC checkout remains usable without live credentials. New live Flow links are unavailable while the trusted receipt RPC is unset; the HTTP fake alone is intentionally insufficient. Historical fake links may point to **http://localhost:14143**, but visiting them never changes invoice state. Do not configure a real RPC for synthetic fake payments.
Seeding also configures a fixed **watch-only regtest BTC wallet** (no private keys are
saved), so checkout has an on-chain payment method. The well-known development mnemonic is public
and must never hold real funds. The helper uses only Python's standard library. Override
`BTCPAY_DEV_URL`, `BTCPAY_DEV_EMAIL`, `BTCPAY_DEV_PASSWORD`, or `BTCPAY_DEV_STORE_NAME` when needed.
For production isolation, `BTCPAY_DEV_URL` must be loopback; API redirects and environment proxies
are disabled.
`BTCPAY_DEV_STARTUP_TIMEOUT` controls the readiness wait in seconds (default 300). Seeding stores
an unrestricted key for the disposable admin in `artifacts/dev/api-key` with owner-only permissions;
routine calls use that key to avoid Basic-auth expiry and login throttling. The key is ignored by Git
and automatically replaced if stale. Basic auth is also enabled as a recovery path. If both local
authentication methods are lost, enable **Greenfield Basic Auth** in the local user's settings or
recreate the stack with `down --volumes`.

Stop the stack while retaining data, or delete all local harness data and start fresh:

```bash
docker compose -f dev/docker-compose.yml down
docker compose -f dev/docker-compose.yml down --volumes
```

### Run the CI gate in the harness

Use the following command to run the exact Release build, plugin and helper tests, package checks, and
`scripts/ci.sh` gate in the pinned SDK container rather than relying on a host .NET installation:

```bash
./dev/ci.sh
```

The working tree and a persistent NuGet cache are mounted into that container. CI currently has
no separate lint step; the command above is the complete CI test subset. Python helpers can be
syntax-checked with `python3 -m compileall dev`, and Compose configuration with
`docker compose -f dev/docker-compose.yml config --quiet`.

## Run against the local BTCPay checkout

From the repository root:

```bash
./plugin-register.sh
(cd submodules/btcpayserver/BTCPayServer.Tests && docker compose up -d dev)
dotnet run --project submodules/btcpayserver/BTCPayServer --launch-profile 'Bitcoin-HTTPS'
```

The registration script builds the Debug plugin and writes its absolute assembly path as `DEBUG_PLUGINS`
in `submodules/btcpayserver/BTCPayServer/appsettings.dev.json`. It **replaces** that local file;
back up any existing settings first. The file is ignored by the host checkout. For a separate 2.5.0
source checkout, set `DEBUG_PLUGINS` to the same absolute DLL path in that checkout's development settings.
Rebuild after changes and restart BTCPay (or use a breakpoint in `Plugin.Execute` in your debugger).

Look for `Running plugin BTCPayServer.Plugins.Fireblocks - 0.1.8` in the startup logs and the entry
in **Server Settings → Plugins**. Configure the store through **Plugins → Fireblocks Flow**.
Delete the generated `appsettings.dev.json` (or remove its `DEBUG_PLUGINS` entry) to unregister.
Stop development dependencies with `docker compose down` from `BTCPayServer.Tests` when finished.

### Load via a plugins directory

Alternatively, stop a local compatible BTCPay instance and publish:

```bash
dotnet publish src/BTCPayServer.Plugins.Fireblocks -c Release -o artifacts/fireblocks
```

Copy the **contents** of `artifacts/fireblocks` into
`<BTCPay data directory>/Plugins/BTCPayServer.Plugins.Fireblocks/`, so that the DLL is at
`Plugins/BTCPayServer.Plugins.Fireblocks/BTCPayServer.Plugins.Fireblocks.dll`, then restart BTCPay.
Use the configured data directory (it varies by OS/network/container); the plugin directory name,
assembly filename, and metadata identifier must match. Do not install this copy and a `DEBUG_PLUGINS`
copy simultaneously. Host assemblies are intentionally excluded from the published plugin.
Plugins run with the host's privileges: use a disposable development instance, not production funds.

## CI and release packages

`.github/workflows/ci.yml` runs on every pull request, pushes to `master` (the default branch),
`v*` tag pushes, and manual dispatch. The `nix-flake` job runs `nix flake check`, including the
Nix package build. Actions are SHA-pinned. Only the tag publication job gets
`contents: write`; all builds use `contents: read` and checkout does not persist credentials.
NuGet downloads are cached; build outputs are deliberately rebuilt rather than restored from cache.
Build and publish use `ContinuousIntegrationBuild` and the same pinned source and SDK.

Run the exact CI gate locally:

```bash
bash scripts/ci.sh
```

The pinned host's **PluginPacker** produces an installable `.btcpay` archive and `.btcpay.json`
metadata under `artifacts/package/BTCPayServer.Plugins.Fireblocks/<version>/`, alongside `SHA256SUMS`.
The verifier preserves **all** published files (including future content assets), rejects bundled
host assemblies, normalizes ZIP entry order/timestamps/permissions, and regenerates checksums.
This makes archive construction repeatable for identical publish output; it is not a claim of
bit-for-bit reproducibility across different operating systems or dependency feeds.

Download `fireblocks-plugin` from a workflow run's **Artifacts** section (including PR builds);
GitHub wraps the package files in an outer ZIP. Test results are uploaded separately.
For a release, update the project `<Version>`, `version` in `flake.nix`, and the version assertion
in `PluginTests.cs` (the plugin reads its version from assembly metadata), and the current release documentation. Publication/tagging (`v0.1.8` for this candidate) is a separate operator-approved step after manual testing and merge; passing checks alone do not authorize it. Mismatched tags fail before building.
Both package checks require the version and the published views and SVG to be present as expected.
After both the archive and Nix gates pass, the tag workflow creates a GitHub release and attaches the `.btcpay`,
`.btcpay.json`, and checksums. Rerunning a tag build replaces that release's assets.

Verify downloads with `sha256sum --check SHA256SUMS`. Install the `.btcpay` file via a compatible
BTCPay instance's **Server Settings → Plugins → Upload Plugin** and restart when prompted.
The metadata and checksums are companion files, not separate plugins. Release packages contain the same payment-link, authenticated webhook, reconciliation, and BTCPay settlement integration.

### 0.1.8 staging build and release acceptance

Use the non-release installable artifact for testing. **Do not tag or publish until human approval and the [isolated devnet sweep acceptance](docs/manual-solana-sweeps.md#fresh-environment-evidence) are complete.** The previous [fresh-install wallet recovery acceptance](docs/solana-server-wallet.md#operator-devnet-acceptance) remains distinct from transfer evidence. The live Flow request changes and their separate pending tenant checks are described in the [quote peg and merchant fee pilot](docs/flow-quote-fee.md). Base Sepolia checkout remains unchanged.

Verify the top-level Fireblocks fire icon and label align with the neighboring Lightning Address entry (not indented as a child), with existing permissions/link behavior intact.

Use a disposable BTCPay 2.5.0 regtest instance and the [local fake provider](#local-fake-provider-and-failure-modes), not live credentials or funds. Replace the harness's normal plugin publish directory with the built package contents when testing the directory install, or upload the `.btcpay` on a fresh instance. Do not mix installs.

- Check both packages for the nonempty `Resources/fireblocks.svg` and required Razor views. Verify the archive metadata is 0.1.8 and `sha256sum --check SHA256SUMS` passes.
- Sign in as a store owner, follow **Plugins → Fireblocks Flow**, and verify the decorative fire icon left of one label, with no trailing badge. Check normal/active colors in light/dark themes, the rendered configuration page, and that checkout is disabled for an unconfigured store. Check that the configuration route requires store-settings permission.
- Exercise the [native receipt webhook subscription, restart and redelivery checklist](docs/flow-receipt-webhooks.md#before-release), including held results without payments, owning-store isolation, exact amounts and deduplication. No notification alone authorizes fulfillment.
- Exercise the offline synthetic receipt tests described below. The HTTP Flow fake cannot supply independent Solana proof and no longer provides a live-profile payment-credit shortcut. Verify generic unavailable checkout text when the receipt RPC is unset, and that the checkout image URL (normally `/Resources/fireblocks.svg`) returns HTTP 200 with `image/svg+xml`.
- Save a synthetic destination A, then edit it to B with both credential fields blank, navigate away, and reopen the form. Verify B in the form and in `GET /api/v1/stores/<store-id>/payment-methods/FIREBLOCKS-FLOW?includeConfig=true`, without exposing either secret. Use the offline destination-edit and receipt fixtures, not the HTTP fake, for credit assertions.
- Verify a new invoice's stored Flow creation request uses B, while the old attempt still has A and its original settlement evidence. For an upgrade, retain a restricted export of any legacy collection-vault/sweep settings, including unresolved transaction references: those settings must remain unchanged, no Core/vault actions should be present, and no vault operation should run. Manual Solana sweeps require a newly activated owning signer and explicit confirmation; legacy settings never authorize them. Use a synthetic in-flight attempt across a migration in the offline fixtures: without independent receipt proof it must stay uncredited; with supported proof it recovers exactly once. Follow the [upgrade guide](docs/flow-upgrade.md); never start an old spending worker to perform this check.

## Fireblocks Flow configuration

Configure a store under **Plugins → Fireblocks Flow**, or through the BTCPay payment-method Greenfield
endpoint for `FIREBLOCKS-FLOW`:

Network selection is store-scoped, not instance-global. A Base Sepolia staging store and a Solana mainnet store may coexist on the same BTCPay instance, each with its own API token, signing secret and store webhook URL. Reconciliation resolves credentials from the attempt's owning store and validates its immutable creation profile; it does not change or disable the other store.

- **Use Base Sepolia testnet** (`useBaseSepoliaTestnet`), default **false**, including settings created before 0.1.3. False fixes settlement to Solana mainnet USDC. True fixes EVM / Base Sepolia `84532`, Circle test USDC `0x036CbD53842c5426634e7929541eC2318f3dCF7e`, six decimals and `disableSwaps: true`. No freeform chains or contracts. Select at initial setup; ordinary UI/API updates cannot change a configured store's network. Use **Reset Fireblocks setup and change network** with the explicit recovery/signing-loss confirmation. An ordinary reset reconciles known Flow IDs and is denied for genuinely outstanding attempts or unresolved legacy operations. Authenticated, correctly bound terminal execution (`expired`, `cancelled`, or `failed`) with settlement `none` and no funding evidence can release an attempt immediately; a Console “abandoned” label or a local timer cannot. The selected store's blockers, states and known funding/settlement evidence appear on this page. **Reset anyway** is a separate destructive-operation acknowledgement, available only when every affected invoice is actually Expired with its stored deadline at least one hour ago and every attempt is at least one hour old. It requires both recovery/signing-loss and manual-accounting confirmations and the exact displayed attempt list, rechecked server-side under the reset lock. Newer attempts and unresolved outgoing transfers/provisioning cannot be bypassed. Overridden attempts remain `ManualReconciliationRequired`, not failed or paid; erasing credentials stops automatic reconciliation for them. Late deposits may still arrive without provider notifications and need manual accounting. Reset disables checkout, destroys local Fireblocks configuration/secrets and starts blank without a switch-back cache. History and unrelated store settings remain. API deletion of this payment method is denied: disable it instead. The internal `setupId` generation is server-owned, not an operator control. See [Base Sepolia staging instructions](docs/base-sepolia.md).
- **Dynamic environment ID** and **Flow API endpoint** (production default:
  `https://app.dynamic.xyz/api/v0`).
- **Server API token** with `flow.write` permission (covers both payment-link creation and server Flow reads). It is used only by the server-side client for creation and reconciliation. Blank UI
  updates retain the saved token; configuration responses omit the credential.
- **Dynamic webhook signing secret**, an independent secret of 16–512 characters. Blank UI updates retain it;
  configuration responses omit it. Configure one Dynamic webhook per store and use the endpoint and event types below.
- **Acceptable settlement risk states**, a comma-separated store allowlist (default `cleared`).
  Accounting additionally requires the exact documented provider state `cleared`; adding unknown or unsafe
  states cannot widen that rule. Existing stores using `approved` must explicitly change their policy.
  Missing risk and every other state remain unaccounted even if settlement is completed. Dynamic marks
  exchange/deposit-address sources cleared **without screening their funder**; review merchant compliance requirements.
- **Hosted payment base URL** (production default: `https://pay.dynamicauth.com`). Register its origin
  as an allowed CORS origin in Dynamic, as required by the payment-link API.
- **USDC receiving address** (stored as `solanaDestinationAddress` for backward compatibility): a valid base58 address for live mode or nonzero `0x` plus 40 hex digits for test mode. The request has exactly one fixed-profile settlement and one matching destination. Live mode remains Solana mainnet `SOL`/`101`, mint `EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v`, six decimals. No server wallet is needed.
  Changing this setting affects new attempts only; it does not change existing links or settlement evidence.
  Legacy vault metadata is retained but no longer consulted, including its non-production marker; verify mainnet ownership yourself. No automatic address replacement occurs. See the [upgrade guide](docs/flow-upgrade.md).
- **Maximum payment lifetime in minutes**. During initial or lazy prompt creation the plugin sets the
  BTCPay invoice expiration, after successful Flow admission/creation, to the earlier of its existing expiration and this policy deadline, using
  BTCPay's invoice-expiry API for an already-persisted invoice. This keeps checkout and the Flow link on
  the same local lifetime, but successful creation can also shorten other payment methods on that invoice. Rejected admission (including missing RPC configuration) does not shorten them. The service
  re-checks the persisted deadline before shortening; this is not an atomic compare-and-swap if an
  operator concurrently edits invoice expiry. Open checkout also hides the link when its effective local/provider deadline
  passes, even if no status update arrives.

### Independent Solana receipt verification

**Required for new live links; read-only and independent of wallet activation.** The host administrator supplies the single host configuration key **`FIREBLOCKS_SOLANA_RECEIPT_RPC_URL`**, normally as an environment variable or restricted host configuration secret. It cannot be set by a store, invoice, Flow response, wallet helper or browser. No default/public RPC or provider-only fallback exists.

| Control | Safe default / accepted values | Validation and dependencies |
| --- | --- | --- |
| `FIREBLOCKS_SOLANA_RECEIPT_RPC_URL` | Unset: new Solana Flow attempts are unavailable with generic public text; existing links/attempts and history are retained. Set to a trusted, archival-capable HTTPS Solana mainnet RPC URL chosen by the host admin. | At most 2048 characters; DNS hostname, default HTTPS port, no URL userinfo, fragment, loopback or IP literal. Path/query credentials are accepted but treated as secrets; never paste the URL into store settings or tickets. Redirects, cookies and environment proxies are disabled; BTCPay's existing host SSRF policy protects resolved addresses; its explicit host-admin exceptions/disable setting remain host-owned, not a plugin/store bypass. Invalid input fails closed, not to another endpoint. |

Use a trusted service independent of Flow with transaction history, token balance metadata and inner instructions enabled. Each verification pins genesis `5eykt4UsFv8P8NJdTREpY1vzqKqZKvdpKuc147dw2N9d`, checks finalized signature status and requests `getTransaction` at `finalized`. This trusts the configured RPC's chain/history responses; it is not a light client or an independent invoice-identity oracle. The client makes at most three read calls per pass, with one 15-second total deadline, a 5-second connect deadline and 512 KiB per response. No in-call retries or endpoint rotation. HTTP request logging is disabled for this named client so URL credentials cannot enter normal HTTP logs; do not enable external URL/body tracing. Endpoint credentials remain in host configuration, never store data, proof or operator results.

There is no new enable switch: the immutable **live Solana** profile requires the verifier automatically. The RPC setting cannot derive from a receiving address or signer; it is an independent host trust decision. Admission validates configuration, not liveness; outages/wrong-cluster responses surface through the store result described below, without an active monitor or automatic credit. Base Sepolia bypasses this verifier and retains its existing staging-only accounting. Neither this setting, wallet activation nor a funded balance authorizes signing, sweeping or spending. The optional helper and its fixed sweep RPC remain separate and unchanged; Node is not required for receipts.

**Supported settlement shape:** an existing canonical USDC ATA derived from the original owner receiving address (including a server wallet's public owner address), the legacy SPL Token program, mainnet USDC mint and six decimals. Legacy, v0 and v1 transactions are supported (`maxSupportedTransactionVersion: 1`). V0 resolves and validates lookup keys; v1 requires static keys, a consistent signature/header, recent blockhash and complete typed `transactionConfig`, without lookup tables or nonempty loaded addresses. Require success, finalized canonical primary signature, freshness, complete recipient pre/post metadata and a positive recipient **net** raw-integer delta. Sum all outer/inner inbound `Transfer`/`TransferChecked` legs touching that ATA and reconcile them exactly with the delta. Unrelated intermediary transfers, token programs and account creation/closure elsewhere do not need to be one transfer or have unchanged balances. Merchant USDC debits, authority/delegate/freeze/closure changes and additional noncanonical merchant USDC accounts remain held. No current-balance, symbol-only, floating-point or whole-route-total inference is used.

New/missing pre-balance ATAs are explicitly held (`AtaCreationUnsupported`); direct token-account destinations, recipient Token-2022, missing/duplicate metadata, unknown versions and inconsistent lookups remain held. **Fee configuration alone does not reject an exact receipt.** Independently prove at least the full Flow-reported settlement; the invoice price or overpayment buffer never fills missing settlement funds. Exact receipts record the full reported settlement without inferring/subtracting `feeUsd`, whether a configured fee was actually collected or was already included. Gross wallet receipt is counted once. A separately attributable additional fee is evidence, not extra invoice principal: currently accept only one full reported-settlement transfer plus one exact invoice-denominated immutable fee leg (`original requested USD × fee fraction`, in USDC atoms), from the same source in the same outer CPI invocation (or two direct outer token transfers). Both must reach this ATA and sum exactly to its net delta. Other fee bases, rounding, larger embedded unexplained transfers, different sources/invocations or ambiguous extra recipient movements stay held. This narrow supported pattern does not claim all routes collect fees on the invoice amount; actual provider shapes/attribution still require tenant confirmation.

**Freshness and late payments:** compare transaction `blockTime` against the immutable attempt `CreatedAt`, never webhook/retry time. The whole-second chain timestamp must be strictly more than two seconds after creation and not in the host's future. Missing/equal/old/uncertain time is held; a finalized slot alone cannot establish the historical wall-clock creation boundary. This conservative guard assumes a correctly synchronized host clock and trusted RPC/chain block-time estimates; it does not manufacture an exact consensus timestamp. Slots are retained in proof and must agree with finalized signature status. Receipt freshness never moves forward on retry. For BTCPay late-payment accounting, use the later of the existing provider/receipt-time fallback and the on-chain timestamp, never backdate an arrival using an earlier provider timestamp. In-flight expired attempts still go through the existing late/risk/terminal safeguards.

**Single use and invoice identity:** the installation's plugin database has one durable `(mainnet genesis, destination signature)` claim across all stores/attempts. Proof, claim and reservation commit atomically before BTCPay insertion. Same-binding retries are idempotent; competing or changed bindings are held, including known reported candidates and old reservations. Recorder revalidation occurs after network/invoice I/O, before any host payment writes/events. Network/signature-scoped PostgreSQL advisory locks serialize candidate/claim writes with the entire recording critical section, and the attempt row is locked through insertion/event publication; a competing registration cannot become known inside that boundary. Existing store-admission locks remain the outer reset guard across replicas. Plugin transactions run as whole units under the host execution strategy with fresh contexts; no global retry setting is disabled. A receipt proves wallet delivery, **not which invoice the payer intended**. Preserve refreshed Flow ID/environment/memo/request binding; never match invoices by amount/time alone. Shared destinations require trustworthy Flow correlation and operator review of competing claims; use distinct destinations where practical. Independent installations/databases cannot coordinate claims: do not automatically account the same destination receipts in multiple installations. Database backups/restores must preserve claims and historical reservations.

### Merchant fee pilot

**Receipt gate:** fee configuration/request generation is preserved and bound to the immutable attempt. Exact independently verified Flow-reported receipts can be credited with or without `feeConfig`; malformed/unsupported fee snapshots remain held. Additional fees require the narrow on-chain split evidence above and never increase invoice credit. No configured fee is presumed collected or subtracted. Disabling fees affects new links only; never recreate or rewrite an in-flight fee-bearing request. Provider delivery/routing fees can still make a receipt differ from invoice price: only the fully proved reported settlement is recorded.

New **live USD → Solana USDC** links send `pegStablecoins: true` for 1:1 quote pricing, independently of the fee opt-in. Amount stays exactly the invoice due, swaps remain available, and no quote slippage, BTCPay fee/rate or short-payment tolerance changes. Existing links keep their original requests. Base Sepolia omits both new fields and keeps same-token checkout and existing quote verification.

| Store setting | Safe default / activation | Validation, dependencies and lifetime |
| --- | --- | --- |
| **Enable merchant fee for new live links** (`merchantFeeEnabled`) | **false**, including legacy stores. A rate preset alone never enables charging. Store admin explicitly checks it and **Save settings**. API enable requires explicit `true` using the existing store-settings permission. | Per-store, persisted with Flow settings; only live Solana supports enabling. Unchecked or zero disables; no wallet signer or spending permission is granted. |
| **Merchant fee (basis points)** (`merchantFeeBasisPoints`) | Preset **20 bps = 0.2%**, inactive until enabled. | JSON/form integer **0–20**; 1–20 when enabled, 0 turns off. Noninteger, ambiguous case-variant duplicate fields, negative, overflow and >20 reject server-side (`FireblocksStoreConfig.Parse`/`Validate`, tested in `FlowMerchantFeeTests`). `20 / 10000m` becomes JSON number `0.002`, not percent units. No arbitrary fee recipient: use the same validated `solanaDestinationAddress` as this attempt. |

For the pilot: confirm the receiving address, explicitly enable the fee at **20 bps**, review the displayed **0.2%** and destination, then save. For a hosted wallet, first activate/restore it and choose **Use as Flow settlement address**, then save the receiving address and fee opt-in; activation by itself never redirects checkout or enables fees. Normal UI saves preserve the choice; API edits omitting either new field retain that store's saved value (or the safe default for an unconfigured store). To roll back fees for **future** links, uncheck and save, or save 0 bps. Do not replace in-flight links: their immutable fee/recipient remain unchanged. Network reset clears the fee settings with the rest of the setup. The fee pilot adds no environment variables, budgets or sweep controls. Live receipt verification has the separate, documented host RPC prerequisite above.

Coverage is **route-dependent**: direct wallet transfers and exchange payments do not carry the added fee. Swaps and deposit-address payments may carry it depending on provider/chain support; Solana-to-Solana deposit-address routes may collect none. No guarantee of fee collection or net delivery. Separate merchant fees never count as customer payment; short principal stays short. Provider rejection is surfaced without silently dropping peg/fee settings. Before rollout, an operator must confirm same-address recipient support, payer-visible costs, unchanged principal target and distinguishable fee/principal evidence in the tenant. See the [design, limits and pending manual validation matrix](docs/flow-quote-fee.md).

### Optional Solana server wallet

**Default: absent.** Ordinary Flow requires no signer, Node runtime or wallet credentials. To opt in on BTCPay 2.5.0, install the plugin as usual and deploy the [optional signer host](docs/solana-server-wallet.md#install-the-optional-signer) (Node 24 and the pinned Dynamic SVM SDK). There are no new environment variables. If the helper is not installed or cannot start, wallet operations fail closed; checkout continues independently. Wallet setup is not offered for Base Sepolia.

In **Plugins → Fireblocks Flow → Solana server wallet**, use the following inputs only for wallet operations:

| Input | Default and use | Validation and lifetime |
| --- | --- | --- |
| Dynamic wallet environment ID | Unset. Explicit Dynamic Console environment UUID, independent of the saved Flow environment, including on a fresh install. | Nonzero UUID, canonicalized before use. Must match the authenticated package for restore. The API origin is fixed by the SDK, not by Flow's endpoint field. |
| Dedicated wallet API token | Unset. Enable multiple embedded wallets per chain in the Dynamic Console and issue a token scoped to the expected environment. Grant only the permissions needed for server wallet creation (Generate) and identity lookup/message signing (Activate or restore); if finer permissions are not available, isolate the wallet environment. Never reuse the Flow token or webhook secret. | Nonblank, printable ASCII, at most 4096 characters; rejected if equal to this store's saved Flow token or webhook secret. Authenticate on each operation. Not stored on Generate or in the file; stored only in the encrypted active signer state until clear/reset. |
| Recovery passphrase | Unset. Choose a strong, unique passphrase and keep it safely **separate** from the file. | 16–256 characters with non-whitespace content. Used only for recovery-file encryption/decryption, never stored or sent to Dynamic. |
| Recovery file | Unset. Download on Generate and upload the same file for activation or restore. | Maximum 128 KiB, authenticated format v1 only. Restore verifies wallet identity, environment and an off-chain signing challenge before any write. Existing local owners cannot be replaced implicitly. |

Generate only when you intend to create a wallet remotely. A failed download can leave a remote wallet: retry may create a different wallet, but no address was selected for checkout. Activate or restore takes the original file, passphrase and authorized environment access, not the original database or host encryption keys. After activation, **Use as Flow settlement address** only fills the field; you still have to **Save settings**. Another compatible store can paste the public address without receiving signing access. **Clear local setup** requires confirmation and leaves checkout, history, assets and backups unchanged; detach does not redirect funds. **Reset Fireblocks setup and change network** additionally disables checkout, blanks the profile and erases its signer/token without caching them for switch-back. Unresolved Solana sweeps block both clear and network reset, including across restart. Both operations erase the saved sweep recipient and unused review; restoring or switching back never revives them. Terminal sweep history is retained and does not itself block reset. See the [security and recovery notes](docs/solana-server-wallet.md).

### Manual Solana USDC sweeps

**Default: inactive.** No sweep recipient or review, no automatic transfer, no new environment variables. Only a Solana mainnet store's own active signer exposes **Manual Solana USDC sweeps**. A pasted Flow receiving address grants no signing rights, and Base Sepolia remains checkout-only. Install the matching optional signer and plugin as described above; allow outbound HTTPS to the fixed `https://api.mainnet-beta.solana.com` RPC as well as Dynamic. The helper verifies the full mainnet genesis hash; there is no configurable network, token or RPC override. RPC unavailability fails closed without affecting checkout.

1. Save one exact, on-curve Solana **sweep-to wallet address**, different from the source, separate from the Flow receiving address. This validates the recipient and token account without spending or redirecting checkout.
2. Enter a positive USDC amount, at most six decimals with no rounding, and select **Review sweep**. The source is the active wallet, asset is official mainnet USDC (6 decimals), available balance is its associated token account. Review the exact recipient, amount, available USDC, SOL fee balance, transaction fee and recipient token-account creation estimate. This pooled balance may include receipts from other stores.
3. Explicitly confirm that review within five minutes. Confirmation revalidates the owning signer, recipient generation, balances and fees; increased fees require a new review. Recipient save, clear/reset or signer replacement invalidates the review. The dedicated wallet token also needs authorized transaction-signing permission. Restore alone never authorizes a transfer.
4. Track the original signature. **Pending reconciliation** is not payment success/failure; only a finalized RPC signature status becomes **Verified success/failure**. Double clicks and lost responses return the same submission. Tracking may replay only the already persisted signed bytes, never re-sign or replace the payment. History survives clear/reset, and invoice/payment accounting is untouched.

**Moving a spending wallet between installations:** reconcile all outgoing signatures on the old installation before recovery, export its public transaction history for your records, then permanently stop/retire the old signing host. Never operate independent installations for the same wallet concurrently. The recovery file contains signing material, not pending transactions; a fresh database cannot discover or lock another installation's journal. Losing the old journal does not prove that no transfer is pending. Reconcile independently before authorizing any new transfer. Within one database (including replicas and restarts), the wallet lock and durable pending guard are enforced automatically.

Unknown/expired signatures deliberately remain unresolved rather than assuming nonpayment from RPC absence. New sweeps, clear and reset stay blocked. Check RPC availability and the original on-chain signature; do not delete the journal or send a replacement. No scheduler, threshold, automation, swaps, bridge, Core/Vault access, EVM signing or auto-fueling is included. See the [design and validation evidence](docs/manual-solana-sweeps.md).

### Checkout behavior

Only fixed-amount **USD** invoices are supported. Requests use payment mode with `currency: "USD"`;
the requested USD value is persisted separately from any eventual token settlement amount. Every
attempt stores its immutable creation JSON, monotonic attempt number, invoice/attempt correlation,
provider endpoint/environment (never the credential), Flow ID, hosted URL, requested USD amount, and
local/provider expiries in the plugin's PostgreSQL schema. A unique invoice/attempt-number constraint
prevents concurrent processes from issuing duplicate creation calls. Only definite pre-creation
rejections can produce another attempt in this release, and failed-attempt history is preserved.
Created links are never replaced merely because local or provider deadlines pass: the payer may already
have broadcast a payment. Created attempts with a Flow ID are reconciled automatically; an uncertain creation
without a Flow ID remains blocked rather than being retried blindly. Checkout suppresses an expired or
amount-mismatched link instead of renewing it unsafely.

The checkout displays only the hosted URL and public attempt metadata. Expired links, and links whose
fixed amount no longer matches the invoice balance after another payment method is used, are suppressed
instead of presenting a stale charge. There is no browser-return settlement endpoint, and opening a
link does not add a BTCPay payment or change invoice state.

### Dynamic webhooks and reconciliation

For each store, register this HTTPS URL in Dynamic, replacing `<store-id>` and the BTCPay origin:

```text
https://<btcpay-host>/stores/<store-id>/fireblocks/webhook
```

Subscribe only to `flow.execution.updated`, `flow.settlement.updated`, and `flow.risk.updated`.
Dynamic must send `x-dynamic-signature-256` as the lowercase or uppercase hexadecimal HMAC-SHA256 of
the **unmodified request body**, optionally prefixed with `sha256=`, using the store's webhook signing
secret. Verification uses a constant-time comparison. The endpoint accepts at most 1 MiB, returns no
provider details, and does not log signatures, secrets, or payloads. Invalid signatures and malformed or
unsupported envelopes are rejected without a receipt or payment write. A valid supported event is saved
with its Dynamic `eventId` before any success response; duplicate IDs do not create another receipt.
The envelope uses `eventName`, top-level `environmentId`, and `data.flowId`, not `type` or delivery `messageId`.

A webhook is only a wake-up. Every supported notification and every periodic pass fetches current state
from `GET <api-endpoint>/server/<environment-id>/flow/<flow-id>` with the server API credential. The
poller runs at BTCPay startup and every minute for created attempts with stored Flow IDs, so missed
notifications and process restarts converge on provider state. Startup also replays idempotent BTCPay
invoice-evaluation requests for invoices with settled attempts, retrying until the first repair pass
succeeds. This closes the crash window after payment insertion but before the original in-memory
watcher notification completes. Duplicate and out-of-order notifications
are safe because stale webhook transitions are never applied directly. Provider/API failures leave the
attempt outstanding and are retried. Disabling checkout does not disable reconciliation of existing attempts. The explicit, grace-gated **Reset anyway** operation is different: its affected history remains manual/unresolved and cannot be polled or credited using credentials from a later setup.

Before accounting, reconciliation requires all of the following from the authoritative response:

- exact store/invoice/attempt/Flow binding, environment, payment mode, and memo correlation;
- settlement and destination configuration identical to the immutable creation request;
- the attempt's original fixed profile: live Solana `SOL`/`101` and mainnet USDC mint, or test EVM/`84532` and Circle Base Sepolia test-USDC contract; `USDC`, six decimals, and the original merchant destination;
- settlement status `completed`, usable destination-chain settlement transaction evidence, and a positive exact delivered token amount. Base Sepolia USD payments also require authenticated amount/currency matching the immutable USD request and delivery meeting the exact atomic target of the current version-matched quote, with no tolerance; test funds cannot credit a live-profile prompt;
- execution state `source_confirmed` and risk state exactly `cleared`, also permitted by the store allowlist.
  `source_confirmed` alone, source-token transfers, execution completion, and browser returns are not merchant settlement.

The server read is a bare Flow object. Delivered `settlement.amount` is an atomic-unit integer string;
`25000000` is **25 USDC**, not 25 million USDC. Delivery identity is `settlementTxHash`, not source `txHash`.
Missing delivered amount, hash, network/contract or destination leaves the attempt unaccounted. For Base Sepolia only, missing symbol/decimals can be derived from exact delivered `EVM`/`84532`/canonical Circle-USDC identity; provided contradictory metadata is rejected. Live Solana metadata requirements are unchanged.
The provider's `completed` state is not independent on-chain finality verification. Live Solana must additionally pass the [independent receipt gate](#independent-solana-receipt-verification); missing/unhealthy RPC or held evidence cannot reserve or record payment. Testnet settlement is not evidence of real-value readiness.

One transaction and exact amount are reserved per attempt with a database concurrency check; live Solana also commits an installation-wide unique signature claim and bound proof. A repeated
settlement uses BTCPay's payment primary key for idempotence; changed evidence cannot add another payment
to that attempt. Payments are inserted with `PaymentStatus.Settled` through BTCPay's `PaymentService`,
followed by its normal received-payment event and invoice watcher. The plugin never performs a standalone
manual mark-paid operation.

Live Solana payment rows retain currency `USDC`, six-decimal divisibility and the exact token amount under the existing fixed 1:1 USDC/USD accounting policy. Base Sepolia USD payment rows instead credit the immutable requested amount in `USD` (two decimals), after validating the authenticated completed payment and its quote. The actual USDC received is retained separately in details (`Amount`, `AmountAtomic`, original chain/token/recipient) and the settlement reservation; `CreditedUsd` records the USD credit. Thus 2.004137 USDC can satisfy a $2 USD quote without pretending the tokens were exactly 2 or treating an estimated `amountUsd` as payment proof. No webhook estimate, arbitrary tolerance, current store profile or invented exchange rate authorizes credit. Legacy exact-par test payments are recognized for duplicate recovery only when their existing rate is 1:1 and token/credit evidence agrees.

| Situation                               | Behavior                                                                                                                                                                                                                            |
| --------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Defensive partial/underpayment handling | Live profile: record only exact completed settlement evidence; BTCPay applies partial accounting. Base Sepolia USD profile: actual delivery below its authoritative quote, a changed USD request/currency, deposit mode or insufficient quote evidence cannot credit. Dynamic documents short payments as rejected in payment mode; contradictory completed-underquote fixtures remain rejected defensively. |
| Overpayment                             | Live profile: compare actual verified gross wallet receipt with original requested USD × (1 + 10% + immutable wallet fee fraction). At or above that exact boundary, hold without credit as `OverpaymentReview` in the existing store result. Below it, record the fully proved Flow-reported settlement (not an additional fee); native BTCPay `PaidOver` behavior is unchanged. For 100 USDC: 110.10 at 10 bps, 110.00 with fees disabled. Fractions add, not compound. The optional native receipt webhook reports the persisted hold without changing accounting. Base Sepolia retains its separate original-USD credit policy.                                                                                                                                         |
| Expired link/late settlement            | Do not discard authoritative funds evidence. BTCPay applies its normal late-payment behavior rather than treating execution time as settlement.                                                                                     |
| Multiple attempts                       | Reconcile each stored Flow binding independently; each distinct verified transaction can be a payment, subject to BTCPay idempotence.                                                                                               |
| Risk review/hold                        | Keep the attempt outstanding without a payment; a later authoritative acceptable risk state can settle it.                                                                                                                          |
| Failed/cancelled Flow                   | Do not record a payment even if stale or contradictory webhook data claims execution/settlement progress.                                                                                                                           |
| Duplicate/out-of-order event            | Deduplicate the receipt and read current provider state; never replay webhook transitions.                                                                                                                                          |

### Operational diagnostics

Store-settings operators can sign in and read `GET /stores/<store-id>/fireblocks/receipts/<invoice-id>`. The cookie-authenticated owning-store policy returns only that store's attempts: `attemptId`, `state`, bounded `reason`, `observedAt`, `revision`, `reportedAmountAtomic`, `verifiedAmountAtomic`, and `retryAt`. No customer details, provider/RPC payloads, errors, URL, credentials or other-store claim identity are returned. This read-only result exists **without a payment**. Version 0.1.8 also exposes it through the opt-in native store event **`FireblocksFlowReceiptVerificationChanged`**: see the [v1 event contract, subscription setup, examples and native delivery guarantees](docs/flow-receipt-webhooks.md). Native BTCPay owns filtering, signing, history, retries and redelivery. No custom outbound settings or transport are added; receipt notifications never authorize fulfillment or replace normal invoice/payment events.

- `not_observed`: no new receipt observation, including untouched historical payments. Never infer verified from historical `Settled` alone.
- `pending`: normal unpaid/execution/settlement progress is `AwaitingProvider`, polled every minute without accumulating verification failures. Ordinary no-payment cancellation/expiry is `ProviderTerminal` only when there is no prior reported settlement signature or reservation, with no receipt retry after the terminal transition. `ProviderUnavailable`, `ConfigurationMissing`/`ConfigurationInvalid`, `RpcUnavailable` and `NotFinalized` are distinct retryable verification/service problems; no credit. Restore original credentials/trusted RPC configuration or wait for finality/history recovery.
- `held`: contradictory, old, incomplete or unsupported evidence; e.g. `ProviderEvidenceHeld`, `AmountMismatch`, `WrongNetwork`, `AtaCreationUnsupported`, `AmbiguousMovements`, `MerchantFeeAttributionUnsupported`, `OverpaymentReview`, `SignatureConflict`. Review the original attempt/signature and supported shape; do not delete claims or fabricate proof.
- `verified`: `FinalizedReceipt` with a persisted claim/proof; host insertion may still be pending/rejected. It is not a promise the invoice is paid. Check the normal BTCPay invoice/payment views.

Amounts are exact base-unit strings: reported amount is the Flow settlement; verified amount is actual gross recipient net delivery, including a separately proved additional fee once. The proof separately binds reported settlement and additional fee; invoice credit excludes the latter. Unknown is `null`, known zero is `"0"` (negative contradictory deltas can also be reported). Revision changes only on meaningful result/amount/candidate transitions, not every poll; observation time refreshes independently. Existing reconciliation retries RPC/finality/service problems with durable 1, 2, 4, 8, then at most 15-minute backoff (no retry-count timeout credit). Held evidence is rechecked at most every 15 minutes by polling; a new authenticated event can trigger an earlier fresh check. Neither a timer nor an administrative reset bypasses proof. Reset-retired attempts remain manual accounting, not automatically verified/paid.

A previously reported settlement signature remains evidence before verification/reservation. Later contradictory unpaid, in-progress or terminal reads leave the attempt unresolved and eligible for reconciliation, preserving its signature, reported/observed amounts and existing hold reason (including `OverpaymentReview`). A pending candidate becomes held for review instead. Atomic terminal and diagnostic updates reject stale polls after concurrent candidate registration; contradictory responses never authorize credit.

Inspect redacted attempt state, provider/risk status, last reconciliation, reservation, and exact amount:

```bash
docker compose -f dev/docker-compose.yml exec -T postgres psql -U postgres -d btcpayserver \
  -c 'SELECT invoice_id, attempt_number, state, flow_id, requested_usd, provider_status, risk_status, last_reconciled_at, settlement_transaction_id, settlement_amount, settlement_amount_atomic, error FROM "Fireblocks".fireblocks_payment_attempts ORDER BY created_at;'
```

Authenticated webhook receipts are in `"Fireblocks".fireblocks_webhook_events` (`id`, `store_id`,
`event_type`, `flow_id`, `received_at`, `payload`). Treat payloads as provider-sensitive operational data.
BTCPay payment details contain the corresponding transaction/asset evidence. Application logs emit only
store/invoice/Flow correlation and generic retry diagnostics, not provider response bodies or credentials.
The Fireblocks settings UI exposes only the selected store's unresolved reset blockers, local invoice/attempt IDs, states and safe evidence summaries. Use database access for complete attempt diagnostics and webhook receipts, together with normal BTCPay invoice/payment views. Attempts retained as `ManualReconciliationRequired` after an explicit reset remain unresolved history; they are not paid, failed, or eligible for automatic reconciliation using a later setup.

The offline unit/integration matrix covers the implemented receipt contract; the older HTTP fake exercise is not a successful live-receipt acceptance gate, and a happy-path fake is not
proof of production readiness. Before real funds, verify the deployed Dynamic payload/read schemas,
credential scopes, webhook TLS/secret delivery, risk-state vocabulary, invoice expiry/risk policy, database
backup/migration, monitoring, and operational runbooks against the actual provider environment.

### Local fake provider and failure modes

`./dev/up.sh` starts `flow-fake` on loopback port `14143` and seeds development-only API/webhook secrets.
The development HTTP fake is live-profile-only: it validates the USD/USDC-Solana/expiry/correlation request shape, returns hosted links, serves
authoritative Flow state, and can send signed execution/settlement/risk notifications. Restarting BTCPay
preserves the invoice/attempt/Flow binding. Restarting only the fake clears its in-memory provider state,
which intentionally leaves old attempts with retryable not-found diagnostics. To inspect attempts directly:

```bash
docker compose -f dev/docker-compose.yml exec -T postgres psql -U postgres -d btcpayserver \
  -c 'SELECT invoice_id, attempt_number, state, flow_id, requested_usd, expires_at, provider_expires_at, api_endpoint, environment_id FROM "Fireblocks".fireblocks_payment_attempts;'
```

**Receipt-gate upgrade:** the local HTTP Flow fake does not provide independent chain proof. Without a trusted configured receipt RPC, it cannot create new live attempts; its synthetic hashes cannot pass the verifier. Do not configure a real RPC merely to make synthetic payments pass. The older end-to-end fake-credit script below is retained for provider-contract inspection, but its payment-success assertions are not a receipt-verification acceptance check. Use the offline `SolanaReceiptVerifierTests`, `FlowReceiptIntegrationTests` and `ReceiptActivationTests` instead; they inject only synthetic RPC responses and exercise real PostgreSQL/host writes without funds or credentials.

Legacy fake exercise (not expected to credit under the live receipt gate):

```bash
# Execution/risk rejection, invalid signature, duplicates, exact under/overpayment,
# legacy-rate, existing-payment and BTCPay transitions, then missed-event recovery.
python3 dev/exercise_flow_settlement.py
# Skip the one-minute missed-notification check during short development loops.
python3 dev/exercise_flow_settlement.py --skip-reconciliation
```

The script is a development integration check, not a substitute for the unit policy matrix or provider
acceptance testing. Its control endpoints exist only in the disposable fake and are not plugin endpoints.

Exercise provider rejection or a delayed response by setting the fake mode before startup:

```bash
FLOW_FAKE_MODE=error ./dev/up.sh
FLOW_FAKE_MODE=timeout FLOW_FAKE_TIMEOUT_SECONDS=30 ./dev/up.sh
```

The production API client has a 15-second timeout. After testing a failure, return to
`FLOW_FAKE_MODE=success ./dev/up.sh` for provider-only inspection. Receipt-gated credit assertions must use the offline fixtures rather than a new fake payment attempt. The fake and
its token are strictly development fixtures. Real API endpoints require HTTPS and use BTCPay's SSRF
protection. Plain HTTP/private endpoints work only when the harness explicitly enables
`FIREBLOCKS_ENABLE_LOCAL_FLOW_FAKE=true`; do not enable that escape hatch in production. Real
credentials must never be committed or pasted into documentation.

## License

MIT — see [LICENSE](LICENSE).
