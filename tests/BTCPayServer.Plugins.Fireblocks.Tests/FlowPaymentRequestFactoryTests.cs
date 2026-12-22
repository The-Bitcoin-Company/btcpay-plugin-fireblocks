using System.Text.Json;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Flow;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public class FlowPaymentRequestFactoryTests
{
    [Fact]
    public void ConstructsHostedPaymentModeRequestWithOnlyUsdcSolanaSettlement()
    {
        var config = TestData.Config();

        var request = FlowPaymentRequestFactory.Create(config, "invoice-123", "attempt-456", 25m, 900);

        Assert.Equal("25.00", request.Amount);
        Assert.Equal("USD", request.Currency);
        Assert.Equal(900, request.ExpiresIn);
        Assert.Equal(config.HostedPaymentBaseUrl, request.BaseUrl);
        var settlement = Assert.Single(request.SettlementConfig.Settlements);
        Assert.Equal("preferred_order", request.SettlementConfig.Strategy);
        Assert.Equal("SOL", settlement.ChainName);
        Assert.Equal("101", settlement.ChainId);
        Assert.Equal("USDC", settlement.Symbol);
        Assert.Equal(FireblocksStoreConfig.UsdcMint, settlement.TokenAddress);
        Assert.Equal(6, settlement.TokenDecimals);
        var destination = Assert.Single(request.DestinationConfig.Destinations);
        Assert.Equal("SOL", destination.ChainName);
        Assert.Equal("address", destination.Type);
        Assert.Equal(config.SolanaDestinationAddress, destination.Identifier);
        Assert.Equal("invoice-123", request.Memo.InvoiceId);
        Assert.Equal("attempt-456", request.Memo.PaymentAttemptId);

        var json = JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain(TestData.Credential, json);
        Assert.DoesNotContain("SETTLEMENT_TOKEN", json);
        Assert.DoesNotContain("settledAmount", json);
    }

    [Theory]
    [InlineData(false, 20, 0)]
    [InlineData(true, 0, 0)]
    [InlineData(true, 1, 0.0001)]
    [InlineData(true, 20, 0.002)]
    public void LivePayloadPegsWithoutChangingDueOrSwaps(bool enabled, int bps, decimal fraction)
    {
        var config = TestData.Config();
        config.MerchantFeeEnabled = enabled;
        config.MerchantFeeBasisPoints = bps;
        var request = FlowPaymentRequestFactory.Create(config, "invoice", "attempt", 2.01m, 60);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(request));
        var body = json.RootElement;
        Assert.True(body.GetProperty("pegStablecoins").GetBoolean());
        Assert.Equal("2.01", body.GetProperty("amount").GetString());
        Assert.False(body.TryGetProperty("disableSwaps", out _));
        Assert.False(body.TryGetProperty("slippage", out _));
        if (fraction == 0)
            Assert.False(body.TryGetProperty("feeConfig", out _));
        else
        {
            var recipient = Assert.Single(body.GetProperty("feeConfig").GetProperty("recipients").EnumerateArray());
            Assert.Equal(config.SolanaDestinationAddress, recipient.GetProperty("walletAddress").GetString());
            Assert.Equal(JsonValueKind.Number, recipient.GetProperty("percentage").ValueKind);
            Assert.Equal(fraction, recipient.GetProperty("percentage").GetDecimal());
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(21)]
    [InlineData(int.MaxValue)]
    public void FactoryRejectsInvalidFeeRatherThanSilentlyDroppingIt(int bps)
    {
        var config = TestData.Config();
        config.MerchantFeeEnabled = true;
        config.MerchantFeeBasisPoints = bps;
        Assert.Throws<ArgumentException>(() => FlowPaymentRequestFactory.Create(config, "invoice", "attempt", 25m, 60));
    }

    [Fact]
    public void FeeCannotUseAnUnvalidatedDestination()
    {
        var config = TestData.Config();
        config.MerchantFeeEnabled = true;
        config.SolanaDestinationAddress = "browser-supplied-invalid";
        Assert.Throws<ArgumentException>(() => FlowPaymentRequestFactory.Create(config, "invoice", "attempt", 25m, 60));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1.001)]
    public void RejectsAmountThatCannotRepresentUsdPayment(decimal amount)
    {
        Assert.Throws<ArgumentException>(() =>
            FlowPaymentRequestFactory.Create(TestData.Config(), "invoice", "attempt", amount, 60));
    }
}
