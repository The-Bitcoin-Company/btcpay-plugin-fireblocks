using BTCPayServer;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Configuration;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public sealed class ReceiptProductionRegistrationTests(ResetDatabase database) : IClassFixture<ResetDatabase>
{
    private ServiceProvider Services()
    {
        using var context = database.CreateDbContext();
        var connection = context.Database.GetConnectionString()!;
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(new BTCPayServerOptions());
        services.Configure<DatabaseOptions>(o => o.ConnectionString = connection);
        services.AddFireblocksPaymentMethod();
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionRetryEnabledFactoryCanCommitAndRetryBothProfileReservations(bool testnet)
    {
        await using var services = Services();
        var factory = services.GetRequiredService<IDbContextFactory<FireblocksDbContext>>();
        await using var context = await factory.CreateDbContextAsync();
        Assert.True(context.Database.CreateExecutionStrategy().RetriesOnFailure); // preserve host behavior
        var repository = new FlowPaymentAttemptRepository(factory);
        var id = Guid.NewGuid().ToString("N");
        var config = TestData.Config(); config.UseBaseSepoliaTestnet = testnet;
        config.SolanaDestinationAddress = testnet ? "0x1111111111111111111111111111111111111111" : ReceiptFixture.Address(3);
        var attempt = new FlowPaymentAttempt { Id = id, StoreId = id, InvoiceId = id, AttemptNumber = 1,
            FlowId = id, CreatedAt = ReceiptFixture.Now.AddMinutes(-5), ExpiresAt = ReceiptFixture.Now.AddMinutes(10),
            ApiEndpoint = config.ApiEndpoint, EnvironmentId = config.EnvironmentId, RequestedUsd = 25m,
            State = FlowAttemptState.Created, RiskStatus = "cleared", ProviderStatus = "pending",
            CreationRequest = System.Text.Json.JsonSerializer.Serialize(FlowPaymentRequestFactory.Create(config, id, id, 25m, 900)) };
        await repository.AddAsync(attempt);
        var evidence = new FlowSettlementEvidence(testnet ? "testnet-hash" : ReceiptFixture.Signature(45), "25", "25000000", 25m,
            ReceiptFixture.Now, config.SolanaDestinationAddress, ReceiptFixture.Now);
        SolanaReceiptProof? proof = null;
        if (!testnet)
        {
            var request = SolanaReceiptRequest.Create(attempt, evidence);
            proof = (await ReceiptFixture.Verifier(new ReceiptFixture.Rpc(ReceiptFixture.Transaction(request))).VerifyAsync(request)).Proof!;
            Assert.True(await repository.RegisterReceiptCandidateAsync(attempt, evidence, ReceiptFixture.Now));
            Assert.True(await repository.ObserveReceiptAsync(attempt, new(ReceiptVerificationState.Pending, ReceiptReason.RpcUnavailable), evidence.AmountAtomic, ReceiptFixture.Now));
        }
        attempt.SettlementTransactionId = evidence.TransactionId; attempt.SettlementAmountAtomic = evidence.AmountAtomic; attempt.SettlementAmount = 25m;
        Assert.True(await repository.ReserveSettlementAsync(attempt, proof));
        Assert.True(await repository.ReserveSettlementAsync(attempt, proof));
        if (!testnet)
        {
            await using var lease = await repository.LockReceiptAsync(attempt, evidence.TransactionId);
            Assert.True(await repository.HasReceiptAuthorizationAsync(attempt, evidence, proof!));
        }
        await context.ReceiptClaims.Where(c => c.AttemptId == id).ExecuteDeleteAsync();
        await context.PaymentAttempts.Where(a => a.Id == id).ExecuteDeleteAsync();
    }

    [Fact]
    public async Task NamedReceiptTransportHasProductionRedirectProxyCookieAndSsrfProtection()
    {
        await using var services = Services();
        var handler = services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(SolanaReceiptVerifier.HttpClientName);
        while (handler is DelegatingHandler delegating)
        {
            Assert.DoesNotContain("Logging", handler.GetType().Name);
            handler = delegating.InnerHandler!;
        }
        var sockets = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(sockets.AllowAutoRedirect); Assert.False(sockets.UseProxy); Assert.False(sockets.UseCookies);
        Assert.Equal(TimeSpan.FromSeconds(5), sockets.ConnectTimeout); Assert.NotNull(sockets.ConnectCallback);
    }
}
