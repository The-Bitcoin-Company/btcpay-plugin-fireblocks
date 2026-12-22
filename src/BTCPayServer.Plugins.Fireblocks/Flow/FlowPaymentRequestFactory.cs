using BTCPayServer.Plugins.Fireblocks.Configuration;

namespace BTCPayServer.Plugins.Fireblocks.Flow;

public static class FlowPaymentRequestFactory
{
    public static bool TryGetProfile(FlowPaymentLinkRequest request, out FireblocksStoreConfig profile)
    {
        var settlement = request.SettlementConfig?.Settlements;
        profile = new FireblocksStoreConfig
        {
            UseBaseSepoliaTestnet = settlement is [{ ChainName: "EVM", ChainId: FireblocksStoreConfig.BaseSepoliaChainId }]
        };
        return settlement is [{ } token] && token.ChainName == profile.ChainName &&
            token.ChainId == profile.ChainId && FireblocksStoreConfig.AddressEquals(profile.ChainName, token.TokenAddress, profile.TokenAddress) &&
            token.Symbol == FireblocksStoreConfig.UsdcSymbol && token.TokenDecimals == FireblocksStoreConfig.UsdcDecimals &&
            (!profile.UseBaseSepoliaTestnet || request.DisableSwaps == true) &&
            request.DestinationConfig?.Destinations is [{ } destination] &&
            destination.ChainName == profile.ChainName && destination.Type == "address" &&
            (profile.UseBaseSepoliaTestnet ? FireblocksStoreConfig.IsValidEvmAddress(destination.Identifier) :
                FireblocksStoreConfig.IsValidSolanaAddress(destination.Identifier));
    }

    public static FlowPaymentLinkRequest Create(
        FireblocksStoreConfig config,
        string invoiceId,
        string paymentAttemptId,
        decimal requestedUsd,
        int expiresInSeconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(invoiceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(paymentAttemptId);
        if (expiresInSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(expiresInSeconds));
        if (config.MerchantFeeError() is { } feeError)
            throw new ArgumentException(feeError, nameof(config));
        if (config.UseBaseSepoliaTestnet
                ? !FireblocksStoreConfig.IsValidEvmAddress(config.SolanaDestinationAddress)
                : !FireblocksStoreConfig.IsValidSolanaAddress(config.SolanaDestinationAddress))
            throw new ArgumentException("A validated settlement destination is required.", nameof(config));

        return new FlowPaymentLinkRequest
        {
            PegStablecoins = config.UseBaseSepoliaTestnet ? null : true,
            FeeConfig = config.MerchantFeePercentage > 0m ? new FlowFeeConfig
            {
                Recipients = [new FlowFeeRecipient
                {
                    WalletAddress = config.SolanaDestinationAddress,
                    Percentage = config.MerchantFeePercentage
                }]
            } : null,
            DisableSwaps = config.UseBaseSepoliaTestnet ? true : null,
            Amount = FireblocksStoreConfig.FormatUsd(requestedUsd),
            Currency = "USD",
            SettlementConfig = new FlowSettlementConfig
            {
                Strategy = "preferred_order",
                Settlements =
                [
                    new FlowSettlement
                    {
                        ChainName = config.ChainName,
                        ChainId = config.ChainId,
                        Symbol = FireblocksStoreConfig.UsdcSymbol,
                        TokenAddress = config.TokenAddress,
                        TokenDecimals = FireblocksStoreConfig.UsdcDecimals
                    }
                ]
            },
            DestinationConfig = new FlowDestinationConfig
            {
                Destinations =
                [
                    new FlowDestination
                    {
                        ChainName = config.ChainName,
                        Type = "address",
                        Identifier = config.SolanaDestinationAddress
                    }
                ]
            },
            Memo = new FlowMemo
            {
                InvoiceId = invoiceId,
                PaymentAttemptId = paymentAttemptId
            },
            ExpiresIn = expiresInSeconds,
            BaseUrl = config.HostedPaymentBaseUrl
        };
    }
}
