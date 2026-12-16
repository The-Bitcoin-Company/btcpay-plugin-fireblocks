#!/usr/bin/env bash
# Real settings forms or settlement recovery on an owned, socket-only fixture DB.
# Prerequisite: scripts/ci.sh built/published the plugin and pinned host.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
repo=$PWD
exercise=dev/exercise_reset_ui.py
wallet=false
package_directory=
while [[ $# -gt 0 ]]; do
  case "$1" in
    --usd-settlement) exercise=dev/exercise_usd_settlement.py; shift ;;
    --wallet) wallet=true; shift ;;
    --package-directory) package_directory=$(realpath "${2:?Package directory required}"); shift 2 ;;
    *) echo "Usage: $0 [--usd-settlement|--wallet] [--package-directory PATH]" >&2; exit 2 ;;
  esac
done
if $wallet && [[ "$exercise" != dev/exercise_reset_ui.py ]]; then
  echo 'Wallet and settlement fixtures are separate exercises' >&2; exit 2
fi
version=$(python3 -c 'import xml.etree.ElementTree as E; print(E.parse("src/BTCPayServer.Plugins.Fireblocks/BTCPayServer.Plugins.Fireblocks.csproj").findtext(".//Version"))')
archive="artifacts/package/BTCPayServer.Plugins.Fireblocks/$version/BTCPayServer.Plugins.Fireblocks.btcpay"
[[ -f submodules/btcpayserver/BTCPayServer/bin/Release/net10.0/BTCPayServer.dll ]]
root=$(mktemp -d /tmp/fb31-ui-XXXXXX)
touch "$root/owned-reset-ui-fixture"
port=$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1]); s.close()')
hostpid=
container=
started=false
cleanup() {
  if [[ -n "$container" ]]; then docker rm -f "$container" >/dev/null 2>&1 || true; fi
  if [[ -n "$hostpid" ]]; then kill "$hostpid" 2>/dev/null || true; wait "$hostpid" 2>/dev/null || true; fi
  if $started; then pg_ctl -D "$root/pg" -m immediate -w stop >/dev/null; fi
  rm -rf "$root"
}
trap cleanup EXIT
trap 'exit 130' INT TERM
mkdir -p "$root/plugins/BTCPayServer.Plugins.Fireblocks" "$root/home"
if [[ -n "$package_directory" ]]; then
  cp -r "$package_directory"/. "$root/plugins/BTCPayServer.Plugins.Fireblocks/"
  # Nix directories are read-only; make only this disposable copy removable.
  chmod -R u+w "$root/plugins"
else
  python3 -m zipfile -e "$archive" "$root/plugins/BTCPayServer.Plugins.Fireblocks/"
fi
[[ -s "$root/plugins/BTCPayServer.Plugins.Fireblocks/BTCPayServer.Plugins.Fireblocks.dll" ]]
initdb -D "$root/pg" -A trust -U fixture --no-locale --encoding=UTF8 > "$root/init.log"
pg_ctl -D "$root/pg" -l "$root/postgres.log" -o "-k $root -h '' -F" -w start >/dev/null
started=true
if $wallet; then
  # Replace only the helper entry point on a disposable container. The mock
  # has no network code; a real wallet token must never be supplied to it.
  container=$(docker run -d --pull=never --network host --entrypoint dotnet \
    --mount "type=bind,source=$root,target=/fixture" \
    --mount "type=bind,source=$repo/dev/wallet_signer_fixture.mjs,target=/opt/btcpay-fireblocks-wallet/signer.mjs,readonly" \
    -e HOME=/fixture/home -e XDG_CONFIG_HOME=/fixture/home/config -e XDG_STATE_HOME=/fixture/home/state \
    -e BTCPAY_PLUGINDIR=/fixture/plugins "fireblocks-wallet-host:$version" BTCPayServer.dll \
    --network=regtest --nodefaultchain=true --postgres='Host=/fixture;Database=postgres;Username=fixture;Pooling=false' \
    --bind="127.0.0.1:$port" --datadir=/fixture/data --disable-registration=false --cheatmode=true)
else
  (
    cd submodules/btcpayserver/BTCPayServer
    exec env -i PATH="$PATH" HOME="$root/home" XDG_CONFIG_HOME="$root/home/config" XDG_STATE_HOME="$root/home/state" \
      BTCPAY_PLUGINDIR="$root/plugins" FIREBLOCKS_ENABLE_LOCAL_FLOW_FAKE=true \
      dotnet bin/Release/net10.0/BTCPayServer.dll --network=regtest --nodefaultchain=true \
      --postgres="Host=$root;Database=postgres;Username=fixture;Pooling=false" \
      --bind="127.0.0.1:$port" --datadir="$root/data" --disable-registration=false --cheatmode=true > "$root/host.log" 2>&1
  ) &
  hostpid=$!
fi
python3 - "$port" <<'PY'
import sys, time, urllib.error, urllib.request
url = f'http://127.0.0.1:{sys.argv[1]}/login'
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
for attempt in range(120):
    try:
        with opener.open(url, timeout=1) as response:
            if response.status == 200:
                break
    except (OSError, urllib.error.URLError):
        pass
    time.sleep(1)
else:
    raise SystemExit('Disposable settings UI did not become ready')
PY
if $wallet; then
  python3 "$repo/$exercise" "$root" "$port" --wallet
  docker logs "$container" > "$root/host.log" 2>&1
  if grep -Eq 'fixture-raw-wallet-output-do-not-leak|fixture-wallet-token-not-a-credential|fixture passphrase not a credential|fixture-only-not-a-real-share' "$root/host.log"; then
    echo 'Wallet fixture data leaked into BTCPay logs' >&2
    exit 1
  fi
  echo 'PASS: BTCPay host logs omit fixture credentials, shares and raw signer output.'
else
  python3 "$repo/$exercise" "$root" "$port"
fi
grep -Fq "Running plugin BTCPayServer.Plugins.Fireblocks - $version" "$root/host.log"
echo "PASS: installed package discovery/startup, plugin $version."
