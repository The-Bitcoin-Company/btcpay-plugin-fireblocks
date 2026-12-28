using System.Text.Json;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public sealed class ReceiptStateConcurrencyTests(ResetDatabase database) : IClassFixture<ResetDatabase>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalTransitionBetweenReservationReadAndSaveCannotReserveOrCredit(bool testnet)
    {
        var repository = new FlowPaymentAttemptRepository(database);
        var config = TestData.Config(); config.UseBaseSepoliaTestnet = testnet;
        config.SolanaDestinationAddress = testnet ? "0x1111111111111111111111111111111111111111" : ReceiptFixture.Address(3);
        var id = Guid.NewGuid().ToString("N");
        var original = new FlowPaymentAttempt { Id = id, StoreId = id, InvoiceId = id, FlowId = id, AttemptNumber = 1,
            CreatedAt = ReceiptFixture.Now.AddMinutes(-5), ExpiresAt = ReceiptFixture.Now.AddMinutes(10),
            ApiEndpoint = config.ApiEndpoint, EnvironmentId = config.EnvironmentId, RequestedUsd = 25m,
            State = FlowAttemptState.Created,
            CreationRequest = JsonSerializer.Serialize(FlowPaymentRequestFactory.Create(config, id, id, 25m, 900)) };
        await repository.AddAsync(original);
        await using var context = database.CreateDbContext();
        var gate = new SavingGate();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<FireblocksDbContext>()
            .UseNpgsql(context.Database.GetConnectionString()).AddInterceptors(gate).Options);
        var candidate = (await repository.GetByFlowIdAsync(id, id))!;
        var evidence = new FlowSettlementEvidence(testnet ? "test-hash" : ReceiptFixture.Signature(50), "25", "25000000", 25m,
            ReceiptFixture.Now, config.SolanaDestinationAddress, null);
        SolanaReceiptProof? proof = null;
        if (!testnet)
        {
            var request = SolanaReceiptRequest.Create(candidate, evidence);
            proof = (await ReceiptFixture.Verifier(new ReceiptFixture.Rpc(ReceiptFixture.Transaction(request))).VerifyAsync(request)).Proof!;
        }
        candidate.SettlementTransactionId = evidence.TransactionId; candidate.SettlementAmountAtomic = evidence.AmountAtomic; candidate.SettlementAmount = 25m;
        var reservation = new FlowPaymentAttemptRepository(factory).ReserveSettlementAsync(candidate, proof);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var terminal = (await repository.GetByFlowIdAsync(id, id))!;
            terminal.State = FlowAttemptState.Cancelled;
            await repository.UpdateReconciliationTerminalAsync(terminal);
        }
        finally { gate.Release.TrySetResult(); }
        Assert.False(await reservation);
        var persisted = (await repository.GetByFlowIdAsync(id, id))!;
        Assert.Equal(FlowAttemptState.Cancelled, persisted.State);
        Assert.Null(persisted.SettlementTransactionId); Assert.Null(persisted.ReceiptProof);
        Assert.False(await context.ReceiptClaims.AnyAsync(c => c.AttemptId == id));
        await using var host = database.Stores.CreateContext();
        Assert.False(await host.Payments.AnyAsync(p => p.InvoiceDataId == id));
        await context.PaymentAttempts.Where(a => a.Id == id).ExecuteDeleteAsync();
    }

    private sealed class SavingGate : SaveChangesInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken ct = default)
        { Entered.TrySetResult(); await Release.Task.WaitAsync(ct); return result; }
    }
}
