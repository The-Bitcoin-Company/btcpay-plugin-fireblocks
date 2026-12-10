# Vault sweeps removed

Manual, interval and connected-exchange vault sweeps are no longer available in the Flow plugin. No replacement sweep mechanism is provided.

Follow the [upgrade and pending-operation reconciliation guide](flow-upgrade.md) to record unresolved external IDs/transaction references, reconcile them in the original Fireblocks workspace and revoke unused Core credentials. Local legacy records are retained, but this plugin never retries or refreshes them. Do not downgrade to replay them.
