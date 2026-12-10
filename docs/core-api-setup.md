# Core API setup removed

Core/Vault APIs are not part of Flow. Core credential setup/testing, collection-vault provisioning/activation and all vault sweeps have been removed.

Use the existing [address-only Flow configuration](../README.md#fireblocks-flow-configuration). Legacy operators should follow the [upgrade and pending-operation reconciliation guide](flow-upgrade.md), including credential revocation and retained-data policy. Do not follow old provisioning instructions or replay pending transfers.
