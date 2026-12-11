#!/usr/bin/env bash
# Fixture-only real BTCPay payment insertion and invoice-watcher recovery.
set -euo pipefail
exec bash "$(dirname "${BASH_SOURCE[0]}")/test-reset-ui.sh" --usd-settlement
