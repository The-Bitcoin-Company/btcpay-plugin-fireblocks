using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public sealed class ReceiptActivationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://rpc.example.test")]
    [InlineData("https://user:secret@rpc.example.test")]
    public async Task DefaultAndInvalidRpcBlockNewLiveLinksWithoutAnyProviderOrRpcCalls(string? endpoint)
    {
        var database = TestDbContextFactory.Create(); using var connection = database.OwnedConnection;
        var rpc = new ReceiptFixture.Rpc(new System.Text.Json.Nodes.JsonObject());
        var provider = new FakeFlowApiClient();
        var service = new FlowPaymentService(new FlowPaymentAttemptRepository(database), provider,
            new FakeTimeProvider(ReceiptFixture.Now), receiptVerifier: ReceiptFixture.Verifier(rpc, endpoint));
        var exception = await Assert.ThrowsAsync<FlowPaymentCreationException>(() => service.CreateOrGetPaymentLinkAsync(
            "store", "invoice", 25m, ReceiptFixture.Now.AddMinutes(15), TestData.Config()));
        Assert.DoesNotContain("secret", exception.Message); Assert.False(exception.Uncertain);
        Assert.Empty(provider.Requests); Assert.Equal(0, rpc.Calls);
        Assert.Empty(await new FlowPaymentAttemptRepository(database).ListAsync("store", "invoice"));
    }

    [Fact]
    public async Task StandardReadOnlyOptInNeedsNoWalletAndExistingLinkSurvivesUnsetConfiguration()
    {
        var database = TestDbContextFactory.Create(); using var connection = database.OwnedConnection;
        var repository = new FlowPaymentAttemptRepository(database);
        var provider = new FakeFlowApiClient();
        provider.Returns(new FlowPaymentLink("flow-synthetic", "https://pay.dynamic.test/synthetic", null));
        var rpc = new ReceiptFixture.Rpc(new System.Text.Json.Nodes.JsonObject());
        var service = new FlowPaymentService(repository, provider, new FakeTimeProvider(ReceiptFixture.Now),
            receiptVerifier: ReceiptFixture.Verifier(rpc));
        var attempt = await service.CreateOrGetPaymentLinkAsync("store", "invoice", 25m, ReceiptFixture.Now.AddMinutes(15), TestData.Config());
        Assert.Equal(FlowAttemptState.Created, attempt.State); Assert.Single(provider.Requests); Assert.Equal(0, rpc.Calls);
        var unconfigured = new FlowPaymentService(repository, provider, new FakeTimeProvider(ReceiptFixture.Now));
        Assert.Equal(attempt.Id, (await unconfigured.CreateOrGetPaymentLinkAsync("store", "invoice", 25m,
            ReceiptFixture.Now.AddMinutes(15), TestData.Config())).Id);
        Assert.Single(provider.Requests);
        await Assert.ThrowsAsync<FlowPaymentCreationException>(() => unconfigured.CreateOrGetPaymentLinkAsync("store", "new-invoice", 25m,
            ReceiptFixture.Now.AddMinutes(15), TestData.Config()));
        Assert.Empty(await repository.ListAsync("store", "new-invoice"));
    }

    [Fact]
    public async Task RetryBackoffIsDurableBoundedAndObservationRevisionTracksOnlyMeaningfulChanges()
    {
        var database = TestDbContextFactory.Create(); using var connection = database.OwnedConnection;
        var repository = new FlowPaymentAttemptRepository(database);
        var provider = new FakeFlowApiClient(); provider.Returns(new FlowPaymentLink("flow", "https://pay.dynamic.test/synthetic", null));
        var service = new FlowPaymentService(repository, provider, new FakeTimeProvider(ReceiptFixture.Now), receiptVerifier: new FakeReceiptVerifier());
        var attempt = await service.CreateOrGetPaymentLinkAsync("store", "invoice", 25m, ReceiptFixture.Now.AddMinutes(15), TestData.Config());
        var delays = new[] { 1, 2, 4, 8, 15, 15, 15, 15, 15, 15, 15 };
        var now = ReceiptFixture.Now;
        long? revision = null;
        foreach (var delay in delays)
        {
            attempt = (await new FlowPaymentAttemptRepository(database).GetByFlowIdAsync("store", "flow"))!;
            Assert.True(await repository.ObserveReceiptAsync(attempt, new(ReceiptVerificationState.Pending, ReceiptReason.RpcUnavailable), "25000000", now));
            revision ??= attempt.VerificationRevision;
            Assert.Equal(revision, attempt.VerificationRevision);
            Assert.Equal(now.AddMinutes(delay), attempt.VerificationRetryAt);
            now = now.AddMinutes(delay);
        }
        Assert.Null(attempt.VerifiedAmountAtomic);
        Assert.False(await repository.ObserveReceiptAsync(attempt, new(ReceiptVerificationState.Verified, ReceiptReason.FinalizedReceipt), "25000000", now));
        Assert.True(await repository.ObserveReceiptAsync(attempt, new(ReceiptVerificationState.Held, ReceiptReason.AmountMismatch, "0"), "25000000", now));
        var saved = (await repository.GetByFlowIdAsync("store", "flow"))!;
        Assert.Equal("0", saved.VerifiedAmountAtomic); Assert.True(saved.VerificationRevision > revision);
        Assert.Null(saved.SettlementTransactionId); Assert.Null(saved.ReceiptProof);
    }

    [Fact]
    public async Task BaseSepoliaProfileDoesNotNeedOrCallSolanaRpc()
    {
        var database = TestDbContextFactory.Create(); using var connection = database.OwnedConnection;
        var provider = new FakeFlowApiClient(); provider.Returns(new FlowPaymentLink("test-flow", "https://pay.dynamic.test/test", null));
        var config = TestData.Config(); config.UseBaseSepoliaTestnet = true;
        config.SolanaDestinationAddress = "0x1111111111111111111111111111111111111111";
        var service = new FlowPaymentService(new FlowPaymentAttemptRepository(database), provider, new FakeTimeProvider(ReceiptFixture.Now));
        var attempt = await service.CreateOrGetPaymentLinkAsync("store", "invoice", 25m, ReceiptFixture.Now.AddMinutes(15), config);
        Assert.Equal(FlowAttemptState.Created, attempt.State); Assert.Single(provider.Requests);
    }
}
