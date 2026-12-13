#!/usr/bin/env bash
# Real settings forms or settlement recovery on an owned, socket-only fixture DB.
# Prerequisite: scripts/ci.sh built/published the plugin and pinned host.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
repo=$PWD
case "${1:-}" in
  "") exercise=dev/exercise_reset_ui.py ;;
  --usd-settlement) exercise=dev/exercise_usd_settlement.py ;;
  *) echo "Usage: $0 [--usd-settlement]" >&2; exit 2 ;;
esac
[[ $# -le 1 ]]
[[ -f artifacts/publish/BTCPayServer.Plugins.Fireblocks.dll ]]
[[ -f submodules/btcpayserver/BTCPayServer/bin/Release/net10.0/BTCPayServer.dll ]]
root=$(mktemp -d /tmp/fb31-ui-XXXXXX)
touch "$root/owned-reset-ui-fixture"
port=$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1]); s.close()')
hostpid=
started=false
cleanup() {
  if [[ -n "$hostpid" ]]; then kill "$hostpid" 2>/dev/null || true; wait "$hostpid" 2>/dev/null || true; fi
  if $started; then pg_ctl -D "$root/pg" -m immediate -w stop >/dev/null; fi
  rm -rf "$root"
}
trap cleanup EXIT
trap 'exit 130' INT TERM
mkdir -p "$root/plugins/BTCPayServer.Plugins.Fireblocks" "$root/home"
cp -r artifacts/publish/. "$root/plugins/BTCPayServer.Plugins.Fireblocks/"
initdb -D "$root/pg" -A trust -U fixture --no-locale --encoding=UTF8 > "$root/init.log"
pg_ctl -D "$root/pg" -l "$root/postgres.log" -o "-k $root -h '' -F" -w start >/dev/null
started=true
(
  cd submodules/btcpayserver/BTCPayServer
  HOME="$root/home" XDG_CONFIG_HOME="$root/home/config" XDG_STATE_HOME="$root/home/state" \
  BTCPAY_PLUGINDIR="$root/plugins" FIREBLOCKS_ENABLE_LOCAL_FLOW_FAKE=true \
  exec dotnet bin/Release/net10.0/BTCPayServer.dll --network=regtest --nodefaultchain=true \
    --postgres="Host=$root;Database=postgres;Username=fixture;Pooling=false" \
    --bind="127.0.0.1:$port" --datadir="$root/data" --disable-registration=false --cheatmode=true > "$root/host.log" 2>&1
) &
hostpid=$!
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
python3 "$repo/$exercise" "$root" "$port"
