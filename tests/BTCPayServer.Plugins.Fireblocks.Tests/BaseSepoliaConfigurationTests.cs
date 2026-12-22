using System.Security.Claims;
using System.Text.Json;
using BTCPayServer;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Flow;
using BTCPayServer.Plugins.Fireblocks.Payments;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public sealed class BaseSepoliaConfigurationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FixedProfileAndSameTokenRequest(bool testnet)
    {
        var config = TestData.Config();
        config.UseBaseSepoliaTestnet = testnet;
        if (testnet) config.SolanaDestinationAddress = "0x1111111111111111111111111111111111111111";
        Assert.Empty(config.Validate());
        var request = FlowPaymentRequestFactory.Create(config, "invoice", "attempt", 25m, 900);
        var json = JsonSerializer.Serialize(request);
        var token = JObject.Parse(json);
        Assert.Equal(testnet ? "EVM" : "SOL", (string?)token["settlementConfig"]?["settlements"]?[0]?["chainName"]);
        Assert.Equal(testnet ? "84532" : "101", (string?)token["settlementConfig"]?["settlements"]?[0]?["chainId"]);
        Assert.Equal(testnet ? FireblocksStoreConfig.BaseSepoliaUsdc : FireblocksStoreConfig.UsdcMint,
            (string?)token["settlementConfig"]?["settlements"]?[0]?["tokenAddress"]);
        if (testnet)
        {
            Assert.True((bool)token["disableSwaps"]!);
            Assert.Null(token["pegStablecoins"]);
            Assert.Null(token["feeConfig"]);
        }
        else
        {
            Assert.Null(token["disableSwaps"]); // Live swaps remain available.
            Assert.True((bool)token["pegStablecoins"]!);
        }
        Assert.True(FlowPaymentRequestFactory.TryGetProfile(request, out var bound));
        Assert.Equal(testnet, bound.UseBaseSepoliaTestnet);
    }

    [Theory]
    [InlineData("")]
    [InlineData("11111111111111111111111111111111")]
    [InlineData("0x0000000000000000000000000000000000000000")]
    [InlineData("0x111111111111111111111111111111111111111g")]
    [InlineData("0x1111")]
    public void TestModeRejectsInvalidOrSolanaReceivingAddress(string address)
    {
        var config = TestData.Config();
        config.UseBaseSepoliaTestnet = true;
        config.SolanaDestinationAddress = address;
        Assert.Contains(config.Validate(), error => error.Field == nameof(config.SolanaDestinationAddress));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GreenfieldCannotSwitchNetworkOrRestorePostedGeneration(bool initial)
    {
        var handler = new FireblocksPaymentMethodHandler(null!);
        var old = TestData.Config();
        old.UseBaseSepoliaTestnet = initial;
        old.SetupId = "server-owned";
        var posted = TestData.Config();
        posted.UseBaseSepoliaTestnet = !initial;
        posted.SetupId = "attacker-supplied";
        if (posted.UseBaseSepoliaTestnet) posted.SolanaDestinationAddress = "0x1111111111111111111111111111111111111111";
        var state = new ModelStateDictionary();
        var context = new PaymentMethodConfigValidationContext(null!, state,
            posted.ToStorageToken(handler.Serializer), new ClaimsPrincipal(), old.ToStorageToken(handler.Serializer), new StoreData { Id = "store" });
        await handler.ValidatePaymentMethodConfig(context);
        Assert.False(state.IsValid);
        Assert.Contains(nameof(posted.UseBaseSepoliaTestnet), state.Keys);
        Assert.Equal("server-owned", handler.ParsePaymentMethodConfig(context.Config).SetupId);
    }

    [Fact]
    public void OnlyEvmHexadecimalComparisonIgnoresCase()
    {
        Assert.True(FireblocksStoreConfig.AddressEquals("EVM", FireblocksStoreConfig.BaseSepoliaUsdc, FireblocksStoreConfig.BaseSepoliaUsdc.ToLowerInvariant()));
        Assert.False(FireblocksStoreConfig.AddressEquals("SOL", FireblocksStoreConfig.UsdcMint, FireblocksStoreConfig.UsdcMint.ToLowerInvariant()));
    }

    [Fact]
    public void UpgradeDefaultsLiveAndSecretsStayWriteOnly()
    {
        var handler = new FireblocksPaymentMethodHandler(null!);
        var token = TestData.Config().ToStorageToken(handler.Serializer);
        ((JObject)token).Remove("useBaseSepoliaTestnet");
        var upgraded = handler.ParsePaymentMethodConfig(token);
        Assert.False(upgraded.UseBaseSepoliaTestnet);
        Assert.Equal("101", upgraded.ChainId);
        upgraded.UseBaseSepoliaTestnet = true;
        var response = JObject.FromObject(upgraded, handler.Serializer).ToString();
        Assert.DoesNotContain(upgraded.ApiCredential, response);
        Assert.DoesNotContain(upgraded.WebhookSecret, response);
    }
}
