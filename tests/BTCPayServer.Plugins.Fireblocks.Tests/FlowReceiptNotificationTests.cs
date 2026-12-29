using System.Text.Json;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
    public async Task FirstPersistedObservationEvenAtRevisionZeroAndMeaningfulChangesOnly()
    {
        var repository = new FlowPaymentAttemptRepository(database);
        var attempt = await Seed();
        await using var db = database.CreateDbContext();
        Assert.False(await db.ReceiptNotifications.AnyAsync(n => n.AttemptId == attempt.Id));
        var pending = new SolanaReceiptObservation(ReceiptVerificationState.Pending, ReceiptReason.AwaitingProvider);
        Assert.True(await repository.ObserveReceiptAsync(attempt, pending, null, ReceiptFixture.Now));
        Assert.Equal(0, attempt.VerificationRevision);
        var first = await db.ReceiptNotifications.AsNoTracking().SingleAsync(n => n.AttemptId == attempt.Id);
        Assert.Equal(attempt.StoreId, first.StoreId); Assert.Equal(attempt.InvoiceId, first.InvoiceId);
        var receipt = JsonSerializer.Deserialize<FlowReceiptVerificationResult>(first.Receipt)!;
        Assert.Equal(attempt.Id, receipt.AttemptId); Assert.Equal("pending", receipt.State);
        Assert.Null(receipt.ReportedAmountAtomic); Assert.Null(receipt.VerifiedAmountAtomic);
        Assert.DoesNotContain("secret", first.Receipt); Assert.DoesNotContain("rpc.test", first.Receipt);
        Assert.True(await repository.ObserveReceiptAsync(attempt, pending, null, ReceiptFixture.Now.AddMinutes(1)));
        Assert.Equal(first.Receipt, (await db.ReceiptNotifications.AsNoTracking().SingleAsync(n => n.AttemptId == attempt.Id)).Receipt);

        var stale = (await repository.GetByFlowIdAsync(attempt.StoreId, attempt.FlowId!))!;
        const string large = "18446744073709551615";
        Assert.True(await repository.ObserveReceiptAsync(attempt,
            new(ReceiptVerificationState.Held, ReceiptReason.AmountMismatch, "0"), large, ReceiptFixture.Now.AddMinutes(2)));
        Assert.False(await repository.ObserveReceiptAsync(stale, pending, null, ReceiptFixture.Now.AddMinutes(3)));
        var held = JsonSerializer.Deserialize<FlowReceiptVerificationResult>((await db.ReceiptNotifications.AsNoTracking()
            .SingleAsync(n => n.AttemptId == attempt.Id && n.Revision == 1)).Receipt)!;
        Assert.Equal(large, held.ReportedAmountAtomic); Assert.Equal("0", held.VerifiedAmountAtomic);
        Assert.Equal("held", held.State); Assert.Equal("AmountMismatch", held.Reason);
        Assert.Equal(2, await db.ReceiptNotifications.CountAsync(n => n.AttemptId == attempt.Id));
        Assert.True(await repository.ObserveReceiptAsync(attempt,
            new(ReceiptVerificationState.Held, ReceiptReason.AmountMismatch, "0"), large, ReceiptFixture.Now.AddMinutes(4)));
        Assert.Equal(2, await db.ReceiptNotifications.CountAsync(n => n.AttemptId == attempt.Id));
        await using var host = database.Stores.CreateContext();
        Assert.False(await host.Payments.AnyAsync(p => p.InvoiceDataId == attempt.InvoiceId));
    }

    [Fact]
    public async Task FailedTransactionRollsBackResultAndNotificationTogether()
    {
        var attempt = await Seed();
        await using var db = database.CreateDbContext();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<FireblocksDbContext>()
            .UseNpgsql(db.Database.GetConnectionString()).AddInterceptors(new Rollback()).Options);
        await Assert.ThrowsAsync<IOException>(() => new FlowPaymentAttemptRepository(factory).ObserveReceiptAsync(attempt,
            new(ReceiptVerificationState.Held, ReceiptReason.OverpaymentReview, "28000000"), "28000000", ReceiptFixture.Now));
        var current = (await new FlowPaymentAttemptRepository(database).GetByFlowIdAsync(attempt.StoreId, attempt.FlowId!))!;
        Assert.Null(current.VerificationObservedAt); Assert.Equal(0, current.VerificationRevision);
        Assert.False(await db.ReceiptNotifications.AnyAsync(n => n.AttemptId == attempt.Id));
        // Retry through a fresh repository simulates a process restart.
        Assert.True(await new FlowPaymentAttemptRepository(database).ObserveReceiptAsync(current,
            new(ReceiptVerificationState.Held, ReceiptReason.OverpaymentReview, "28000000"), "28000000", ReceiptFixture.Now));
        Assert.Single(await db.ReceiptNotifications.Where(n => n.AttemptId == attempt.Id).ToArrayAsync());
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task HistoricalObservationIsNotBackfilledByUnchangedPolling(bool observed)
    {
        var attempt = await Seed();
        await using var db = database.CreateDbContext();
        var oldRevision = observed ? 7L : 0L;
        await db.PaymentAttempts.Where(a => a.Id == attempt.Id).ExecuteUpdateAsync(u => u
            .SetProperty(a => a.VerificationObservedAt, observed ? ReceiptFixture.Now : (DateTimeOffset?)null)
            .SetProperty(a => a.ReceiptNotificationBaselined, true)
            .SetProperty(a => a.VerificationRevision, oldRevision));
        var repository = new FlowPaymentAttemptRepository(database);
        var current = (await repository.GetByFlowIdAsync(attempt.StoreId, attempt.FlowId!))!;
        Assert.True(await repository.ObserveReceiptAsync(current,
            new(ReceiptVerificationState.Pending, ReceiptReason.AwaitingProvider), null, ReceiptFixture.Now.AddMinutes(1)));
        Assert.False(await db.ReceiptNotifications.AnyAsync(n => n.AttemptId == attempt.Id));
        Assert.True(await repository.ObserveReceiptAsync(current,
            new(ReceiptVerificationState.Pending, ReceiptReason.NotFinalized), null, ReceiptFixture.Now.AddMinutes(2)));
        Assert.Equal(oldRevision + 1, (await db.ReceiptNotifications.SingleAsync(n => n.AttemptId == attempt.Id)).Revision);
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

    private sealed class Rollback : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result, CancellationToken ct = default)
            => throw new IOException("synthetic failure before commit");
    }
}
