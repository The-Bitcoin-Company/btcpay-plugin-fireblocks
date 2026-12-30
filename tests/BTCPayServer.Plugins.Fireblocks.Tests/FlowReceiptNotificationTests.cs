using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public sealed class FlowReceiptNotificationTests(ResetDatabase database) : IClassFixture<ResetDatabase>
{
    private async Task<FlowPaymentAttempt> Seed()
    {
        var id = Guid.NewGuid().ToString("N");
        var config = TestData.Config(); config.SolanaDestinationAddress = ReceiptFixture.Address(3);
        var attempt = new FlowPaymentAttempt { Id = id, StoreId = "s-" + id, InvoiceId = "i-" + id, FlowId = "f-" + id,
            AttemptNumber = 1, State = FlowAttemptState.Created, RequestedUsd = 25m,
            CreatedAt = ReceiptFixture.Now.AddMinutes(-5), ExpiresAt = ReceiptFixture.Now.AddMinutes(10),
            ApiEndpoint = config.ApiEndpoint, EnvironmentId = config.EnvironmentId,
            Error = "synthetic private diagnostic https://rpc.test/?key=secret",
            CreationRequest = JsonSerializer.Serialize(FlowPaymentRequestFactory.Create(config, "i-" + id, id, 25m, 900)) };
        await new FlowPaymentAttemptRepository(database).AddAsync(attempt);
        return attempt;
    }

    [Fact]
    public async Task RevisionZeroPublishesCommittedImmutableResultAndSuppressesTimestampOnlyAndStaleInputs()
    {
        using var events = new EventAggregator(new BTCPayServer.Logging.Logs());
        var changes = new List<FlowReceiptVerificationChanged>(); var committed = new List<bool>();
        using var sub = events.Subscribe<FlowReceiptVerificationChanged>(e =>
        {
            using var db = database.CreateDbContext();
            var stored = db.PaymentAttempts.AsNoTracking().Single(a => a.Id == e.Receipt.AttemptId);
            committed.Add(FlowReceiptVerificationResult.FromAttempt(stored) == e.Receipt);
            changes.Add(e);
        });
        var repository = new FlowPaymentAttemptRepository(database, events);
        var attempt = await Seed(); Assert.Empty(changes);
        var pending = new SolanaReceiptObservation(ReceiptVerificationState.Pending, ReceiptReason.AwaitingProvider);
        Assert.True(await repository.ObserveReceiptAsync(attempt, pending, null, ReceiptFixture.Now));
        var first = Assert.Single(changes);
        Assert.Equal(0, first.Receipt.Revision); Assert.Equal("pending", first.Receipt.State);
        Assert.Equal(attempt.StoreId, first.StoreId); Assert.Equal(attempt.InvoiceId, first.InvoiceId);
        Assert.Equal(attempt.Id, first.Receipt.AttemptId); Assert.Null(first.Receipt.ReportedAmountAtomic); Assert.Null(first.Receipt.VerifiedAmountAtomic);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(first)); Assert.DoesNotContain("rpc.test", JsonSerializer.Serialize(first));

        // The persisted before-state, not this deliberately stale caller field,
        // determines whether this is a first observation.
        attempt.VerificationObservedAt = null;
        Assert.True(await repository.ObserveReceiptAsync(attempt, pending, null, ReceiptFixture.Now.AddMinutes(1)));
        Assert.Single(changes); Assert.Equal(ReceiptFixture.Now, first.Receipt.ObservedAt);
        var stale = (await repository.GetByFlowIdAsync(attempt.StoreId, attempt.FlowId!))!;
        const string large = "18446744073709551615";
        Assert.True(await repository.ObserveReceiptAsync(attempt,
            new(ReceiptVerificationState.Held, ReceiptReason.AmountMismatch, "0"), large, ReceiptFixture.Now.AddMinutes(2)));
        Assert.False(await repository.ObserveReceiptAsync(stale, pending, null, ReceiptFixture.Now.AddMinutes(3)));
        Assert.Equal(2, changes.Count); var held = changes[1].Receipt;
        Assert.Equal(large, held.ReportedAmountAtomic); Assert.Equal("0", held.VerifiedAmountAtomic);
        Assert.Equal("held", held.State); Assert.Equal("AmountMismatch", held.Reason);
        Assert.True(await repository.ObserveReceiptAsync(attempt,
            new(ReceiptVerificationState.Held, ReceiptReason.AmountMismatch, "0"), large, ReceiptFixture.Now.AddMinutes(4)));
        Assert.Equal(2, changes.Count); Assert.All(committed, Assert.True);
        await using var host = database.Stores.CreateContext();
        Assert.False(await host.Payments.AnyAsync(p => p.InvoiceDataId == attempt.InvoiceId));
    }

    [Fact]
    public async Task RollbackPublishesNothingAndDatabaseRetryPublishesOnlyOnceAfterCommit()
    {
        var attempt = await Seed();
        using var events = new EventAggregator(new BTCPayServer.Logging.Logs());
        var changes = new List<FlowReceiptVerificationChanged>(); using var sub = events.Subscribe<FlowReceiptVerificationChanged>(changes.Add);
        await using var db = database.CreateDbContext();
        var options = new DbContextOptionsBuilder<FireblocksDbContext>().UseNpgsql(db.Database.GetConnectionString());
        var failed = new TestDbContextFactory(options.AddInterceptors(new Rollback()).Options);
        await Assert.ThrowsAsync<IOException>(() => new FlowPaymentAttemptRepository(failed, events).ObserveReceiptAsync(attempt,
            new(ReceiptVerificationState.Held, ReceiptReason.OverpaymentReview, "28000000"), "28000000", ReceiptFixture.Now));
        var current = (await new FlowPaymentAttemptRepository(database).GetByFlowIdAsync(attempt.StoreId, attempt.FlowId!))!;
        Assert.Null(current.VerificationObservedAt); Assert.Equal(0, current.VerificationRevision); Assert.Empty(changes);
        var transient = new TransientOnce();
        var retried = new TestDbContextFactory(new DbContextOptionsBuilder<FireblocksDbContext>()
            .UseNpgsql(db.Database.GetConnectionString(), o => o.EnableRetryOnFailure(1, TimeSpan.Zero, null))
            .AddInterceptors(transient).Options);
        Assert.True(await new FlowPaymentAttemptRepository(retried, events).ObserveReceiptAsync(current,
            new(ReceiptVerificationState.Held, ReceiptReason.OverpaymentReview, "28000000"), "28000000", ReceiptFixture.Now));
        Assert.Equal(2, transient.Saves); Assert.Single(changes);
        Assert.Equal(ReceiptReason.OverpaymentReview, (await new FlowPaymentAttemptRepository(database).GetByFlowIdAsync(attempt.StoreId, attempt.FlowId!))!.VerificationReason);
    }

    [Fact]
    public async Task ConcurrentFirstRevisionZeroObservationsPublishOneLogicalTransition()
    {
        var attempt = await Seed();
        using var events = new EventAggregator(new BTCPayServer.Logging.Logs());
        var changes = new ConcurrentQueue<FlowReceiptVerificationChanged>(); using var sub = events.Subscribe<FlowReceiptVerificationChanged>(changes.Enqueue);
        var second = (await new FlowPaymentAttemptRepository(database).GetByFlowIdAsync(attempt.StoreId, attempt.FlowId!))!;
        await using var db = database.CreateDbContext();
        var gate = new FirstObservationGate();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<FireblocksDbContext>()
            .UseNpgsql(db.Database.GetConnectionString()).AddInterceptors(gate).Options);
        var pending = new SolanaReceiptObservation(ReceiptVerificationState.Pending, ReceiptReason.AwaitingProvider);
        var firstWrite = new FlowPaymentAttemptRepository(factory, events).ObserveReceiptAsync(attempt, pending, null, ReceiptFixture.Now);
        await gate.FirstLocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var secondWrite = new FlowPaymentAttemptRepository(factory, events).ObserveReceiptAsync(second, pending, null, ReceiptFixture.Now.AddSeconds(1));
        try
        {
            await gate.SecondRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(secondWrite.IsCompleted); // waits for the first observation's attempt lock
        }
        finally { gate.Release.TrySetResult(); }
        Assert.All(await Task.WhenAll(firstWrite, secondWrite), Assert.True);
        Assert.Equal(0, Assert.Single(changes).Receipt.Revision);
    }

    [Fact]
    public async Task PublicationFailureDoesNotRetryDatabaseWriteOrReplayAfterRestart()
    {
        var attempt = await Seed();
        var logger = new FailingPublicationLogger();
        using var unavailable = new EventAggregator(new BTCPayServer.Logging.Logs { Events = logger });
        var pending = new SolanaReceiptObservation(ReceiptVerificationState.Pending, ReceiptReason.NotFinalized);
        Assert.True(await new FlowPaymentAttemptRepository(database, unavailable).ObserveReceiptAsync(attempt, pending, null, ReceiptFixture.Now));
        Assert.Equal(1, logger.Calls);
        var stored = (await new FlowPaymentAttemptRepository(database).GetByFlowIdAsync(attempt.StoreId, attempt.FlowId!))!;
        Assert.NotNull(stored.VerificationObservedAt); Assert.Equal(1, stored.VerificationRevision);
        using var restarted = new EventAggregator(new BTCPayServer.Logging.Logs());
        var changes = new List<FlowReceiptVerificationChanged>(); using var sub = restarted.Subscribe<FlowReceiptVerificationChanged>(changes.Add);
        var repository = new FlowPaymentAttemptRepository(database, restarted);
        Assert.Empty(changes); // construction/restart does not scan stored results
        Assert.True(await repository.ObserveReceiptAsync(stored, pending, null, ReceiptFixture.Now.AddMinutes(1)));
        Assert.Empty(changes); // an unchanged poll is not loss compensation
    }

    [Fact]
    public async Task ExistingObservedResultsAreNotBackfilledOnRestartOrUnchangedPoll()
    {
        var attempt = await Seed();
        await using var db = database.CreateDbContext();
        await db.PaymentAttempts.Where(a => a.Id == attempt.Id).ExecuteUpdateAsync(u => u
            .SetProperty(a => a.VerificationObservedAt, ReceiptFixture.Now).SetProperty(a => a.VerificationRevision, 7L));
        using var events = new EventAggregator(new BTCPayServer.Logging.Logs());
        var changes = new List<FlowReceiptVerificationChanged>(); using var sub = events.Subscribe<FlowReceiptVerificationChanged>(changes.Add);
        var repository = new FlowPaymentAttemptRepository(database, events);
        var current = (await repository.GetByFlowIdAsync(attempt.StoreId, attempt.FlowId!))!;
        Assert.Empty(changes);
        Assert.True(await repository.ObserveReceiptAsync(current, new(ReceiptVerificationState.Pending, ReceiptReason.AwaitingProvider), null, ReceiptFixture.Now.AddMinutes(1)));
        Assert.Empty(changes);
        Assert.True(await repository.ObserveReceiptAsync(current, new(ReceiptVerificationState.Pending, ReceiptReason.NotFinalized), null, ReceiptFixture.Now.AddMinutes(2)));
        Assert.Equal(8, Assert.Single(changes).Receipt.Revision);
    }

    [Fact]
    public void ProjectionIsBoundedAndUtcWithoutConvertingUnknownToZero()
    {
        var attempt = new FlowPaymentAttempt { Id = "synthetic", StoreId = "store", InvoiceId = "invoice", AttemptNumber = 1,
            CreatedAt = ReceiptFixture.Now, ExpiresAt = ReceiptFixture.Now, ApiEndpoint = "https://provider.test", EnvironmentId = "env",
            RequestedUsd = 25m, CreationRequest = "{}", State = FlowAttemptState.Created,
            VerificationObservedAt = ReceiptFixture.Now.ToOffset(TimeSpan.FromHours(2)),
            VerificationState = (ReceiptVerificationState)99, VerificationReason = (ReceiptReason)99,
            ReportedAmountAtomic = "https://rpc.test/?secret=fixture", VerifiedAmountAtomic = "0",
            VerificationRetryAt = ReceiptFixture.Now.ToOffset(TimeSpan.FromHours(-2)) };
        var receipt = FlowReceiptVerificationResult.FromAttempt(attempt);
        Assert.Equal("held", receipt.State); Assert.Equal("ProviderEvidenceHeld", receipt.Reason);
        Assert.Null(receipt.ReportedAmountAtomic); Assert.Equal("0", receipt.VerifiedAmountAtomic);
        Assert.Equal(TimeSpan.Zero, receipt.ObservedAt!.Value.Offset); Assert.Equal(TimeSpan.Zero, receipt.RetryAt!.Value.Offset);
    }

    private sealed class FirstObservationGate : DbCommandInterceptor
    {
        private int requests, paused;
        public TaskCompletionSource FirstLocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData data,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal) && Interlocked.Increment(ref requests) == 2)
                SecondRequested.TrySetResult();
            return ValueTask.FromResult(result);
        }
        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData data, int result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal) && Interlocked.Exchange(ref paused, 1) == 0)
            { FirstLocked.TrySetResult(); await Release.Task.WaitAsync(ct); }
            return result;
        }
    }

    private sealed class Rollback : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result, CancellationToken ct = default)
            => throw new IOException("synthetic failure before commit");
    }
    private sealed class TransientOnce : SaveChangesInterceptor
    {
        public int Saves { get; private set; }
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result, CancellationToken ct = default)
        {
            if (++Saves == 1) throw new NpgsqlException("synthetic transient failure before commit", new IOException());
            return ValueTask.FromResult(result);
        }
    }
    internal sealed class FailingPublicationLogger : ILogger
    {
        public int Calls { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? error, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, error).Contains(nameof(FlowReceiptVerificationChanged), StringComparison.Ordinal))
            { Calls++; throw new IOException("synthetic publication failure"); }
        }
    }
}
