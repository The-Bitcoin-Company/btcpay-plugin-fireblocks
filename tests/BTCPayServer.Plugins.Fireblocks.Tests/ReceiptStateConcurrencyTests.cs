using System.Data.Common;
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
    public async Task TerminalTransitionBeforeReservationRowLockCannotReserveOrCredit(bool testnet)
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
        using var events = new EventAggregator(new BTCPayServer.Logging.Logs());
        var changes = new List<FlowReceiptVerificationChanged>(); using var sub = events.Subscribe<FlowReceiptVerificationChanged>(changes.Add);
        var reservation = new FlowPaymentAttemptRepository(factory, events).ReserveSettlementAsync(candidate, proof);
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
        Assert.Empty(changes);
        await using var host = database.Stores.CreateContext();
        Assert.False(await host.Payments.AnyAsync(p => p.InvoiceDataId == id));
        await context.PaymentAttempts.Where(a => a.Id == id).ExecuteDeleteAsync();
    }

    [Fact]
    public async Task AtomicTerminalUpdateRejectsFreshUnreservedReportedSignature()
    {
        var repository = new FlowPaymentAttemptRepository(database);
        var (original, evidence) = await SeedReportedAttemptAsync(repository);
        var held = await RegisterHeldCandidateAsync(repository, original, evidence);
        var terminal = (await repository.GetByFlowIdAsync(original.StoreId, original.FlowId!))!;
        terminal.State = FlowAttemptState.Cancelled; terminal.Error = "Unpaid terminal snapshot.";
        await repository.UpdateReconciliationTerminalAsync(terminal);
        var current = (await repository.GetByFlowIdAsync(original.StoreId, original.FlowId!))!;
        Assert.Equal(FlowAttemptState.Created, current.State);
        Assert.Equal(held.ReportedSignature, current.ReportedSignature);
        Assert.Equal(held.ReportedAmountAtomic, current.ReportedAmountAtomic);
        Assert.Equal(held.VerifiedAmountAtomic, current.VerifiedAmountAtomic);
        Assert.Equal(ReceiptReason.OverpaymentReview, current.VerificationReason); Assert.Equal(held.Error, current.Error);
        Assert.Null(current.SettlementTransactionId);
        await using var context = database.CreateDbContext();
        await context.PaymentAttempts.Where(a => a.Id == original.Id).ExecuteDeleteAsync();
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task StaleLifecycleObservationAndDiagnosticCannotOverwriteConcurrentCandidate(bool terminal)
    {
        using var events = new EventAggregator(new BTCPayServer.Logging.Logs());
        var changes = new List<FlowReceiptVerificationChanged>(); using var sub = events.Subscribe<FlowReceiptVerificationChanged>(changes.Add);
        var repository = new FlowPaymentAttemptRepository(database, events);
        var (original, evidence) = await SeedReportedAttemptAsync(repository);
        var stale = (await repository.GetByFlowIdAsync(original.StoreId, original.FlowId!))!;
        stale.ProviderStatus = terminal ? "expired" : "initiated"; stale.RiskStatus = "unknown"; stale.Error = "Stale lifecycle snapshot.";
        stale.LastReconciledAt = ReceiptFixture.Now.AddSeconds(1);
        await using var context = database.CreateDbContext();
        var gate = new SavingGate();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<FireblocksDbContext>()
            .UseNpgsql(context.Database.GetConnectionString()).AddInterceptors(gate).Options);
        var staleObservation = new FlowPaymentAttemptRepository(factory, events).ObserveReceiptAsync(stale,
            new(ReceiptVerificationState.Pending, terminal ? ReceiptReason.ProviderTerminal : ReceiptReason.AwaitingProvider), null, ReceiptFixture.Now.AddSeconds(1));
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        FlowPaymentAttempt candidate;
        try { candidate = await RegisterHeldCandidateAsync(repository, original, evidence); }
        finally { gate.Release.TrySetResult(); }
        Assert.False(await staleObservation); // Re-read under the row lock rejects the stale revision before saving.
        await repository.UpdateReconciliationDiagnosticAsync(stale);
        if (terminal) { stale.State = FlowAttemptState.Cancelled; await repository.UpdateReconciliationTerminalAsync(stale); }
        var current = (await repository.GetByFlowIdAsync(original.StoreId, original.FlowId!))!;
        Assert.Equal(FlowAttemptState.Created, current.State);
        Assert.Equal(ReceiptVerificationState.Held, current.VerificationState); Assert.Equal(candidate.VerificationReason, current.VerificationReason);
        Assert.Equal(candidate.ReportedSignature, current.ReportedSignature); Assert.Equal(candidate.ReportedAmountAtomic, current.ReportedAmountAtomic);
        Assert.Equal(candidate.VerifiedAmountAtomic, current.VerifiedAmountAtomic); Assert.Equal(candidate.Error, current.Error);
        Assert.Equal(candidate.ProviderStatus, current.ProviderStatus); Assert.Equal(candidate.RiskStatus, current.RiskStatus);
        Assert.Equal(candidate.LastReconciledAt, current.LastReconciledAt); Assert.Equal(candidate.VerificationRetryAt, current.VerificationRetryAt);
        Assert.Null(current.SettlementTransactionId); Assert.Null(current.ReceiptProof);
        Assert.Equal(new long[] { 1, 2 }, changes.Select(n => n.Receipt.Revision));
        Assert.Equal(new[] { "AwaitingProvider", "OverpaymentReview" }, changes.Select(n => n.Receipt.Reason));
        await context.PaymentAttempts.Where(a => a.Id == original.Id).ExecuteDeleteAsync();
    }

    private async Task<(FlowPaymentAttempt Attempt, FlowSettlementEvidence Evidence)> SeedReportedAttemptAsync(FlowPaymentAttemptRepository repository)
    {
        var config = TestData.Config(); config.SolanaDestinationAddress = ReceiptFixture.Address(3);
        var id = Guid.NewGuid().ToString("N");
        var attempt = new FlowPaymentAttempt { Id = id, StoreId = id, InvoiceId = id, FlowId = id, AttemptNumber = 1,
            CreatedAt = ReceiptFixture.Now.AddMinutes(-5), ExpiresAt = ReceiptFixture.Now.AddMinutes(10),
            ApiEndpoint = config.ApiEndpoint, EnvironmentId = config.EnvironmentId, RequestedUsd = 100m, State = FlowAttemptState.Created,
            CreationRequest = JsonSerializer.Serialize(FlowPaymentRequestFactory.Create(config, id, id, 100m, 900)) };
        await repository.AddAsync(attempt);
        return (attempt, new FlowSettlementEvidence(ReceiptFixture.Signature(51), "110", "110000000", 110m,
            ReceiptFixture.Now, config.SolanaDestinationAddress, null));
    }

    private static async Task<FlowPaymentAttempt> RegisterHeldCandidateAsync(FlowPaymentAttemptRepository repository,
        FlowPaymentAttempt original, FlowSettlementEvidence evidence)
    {
        var candidate = (await repository.GetByFlowIdAsync(original.StoreId, original.FlowId!))!;
        Assert.True(await repository.RegisterReceiptCandidateAsync(candidate, evidence, ReceiptFixture.Now));
        Assert.True(await repository.ObserveReceiptAsync(candidate, new(ReceiptVerificationState.Held, ReceiptReason.OverpaymentReview, evidence.AmountAtomic), evidence.AmountAtomic, ReceiptFixture.Now));
        candidate.Error = "Settlement receipt requires review."; candidate.ProviderStatus = "source_confirmed"; candidate.RiskStatus = "cleared";
        candidate.LastReconciledAt = ReceiptFixture.Now;
        await repository.UpdateReconciliationDiagnosticAsync(candidate);
        return candidate;
    }

    // Pause before acquiring the row lock, so the competing writer can commit
    // first. Pausing inside SaveChanges would now hold the row lock and would
    // deliberately serialize the competing update behind this operation.
    private sealed class SavingGate : DbCommandInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal))
            { Entered.TrySetResult(); await Release.Task.WaitAsync(ct); }
            return result;
        }
    }
}
