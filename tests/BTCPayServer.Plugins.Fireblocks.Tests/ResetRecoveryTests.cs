using System.Net;
using System.Text.Json;
using BTCPayServer;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using BTCPayServer.Plugins.Fireblocks.Payments;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public sealed class ResetRecoveryTests(ResetDatabase database) : IClassFixture<ResetDatabase>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    private readonly FireblocksPaymentMethodHandler handler = new(null!);
    private FireblocksStoreGuard Guard() => new(database.Stores, database, new HttpContextAccessor(), new FakeTimeProvider(Now));

    private async Task<(string Store, FlowPaymentAttempt Attempt)> Seed(FlowAttemptState state = FlowAttemptState.Created,
        double expiredMinutes = 61, string invoiceStatus = "Expired", bool hasFlowId = true)
    {
        var store = new StoreData { Id = Guid.NewGuid().ToString("N"), StoreName = "fixture", StoreWebsite = "", DerivationStrategies = "{}", StoreBlob = "{}" };
        var config = TestData.Config();
        store.SetPaymentMethodConfig(handler.PaymentMethodId, config.ToStorageToken(handler.Serializer));
        var invoiceId = Guid.NewGuid().ToString("N");
        var invoice = new InvoiceData { Id = invoiceId, StoreDataId = store.Id, Status = invoiceStatus };
        invoice.SetBlob(new InvoiceEntity { Id = invoiceId, StoreId = store.Id, Currency = "USD", ExpirationTime = Now.AddMinutes(-expiredMinutes) });
        await using (var host = database.Stores.CreateContext())
        {
            host.Stores.Add(store);
            host.Invoices.Add(invoice);
            await host.SaveChangesAsync();
        }
        var attempt = new FlowPaymentAttempt
        {
            Id = Guid.NewGuid().ToString("N"), StoreId = store.Id, InvoiceId = invoiceId, AttemptNumber = 1,
            State = state, CreatedAt = Now.AddHours(-2), ExpiresAt = Now.AddHours(-1), RequestedUsd = 25m,
            ApiEndpoint = config.ApiEndpoint, EnvironmentId = config.EnvironmentId,
            FlowId = hasFlowId ? Guid.NewGuid().ToString("N") : null,
            CreationRequest = string.Empty
        };
        attempt.CreationRequest = JsonSerializer.Serialize(FlowPaymentRequestFactory.Create(config, invoiceId, attempt.Id, 25m, 900));
        await new FlowPaymentAttemptRepository(database).AddAsync(attempt);
        return (store.Id, attempt);
    }

    [Theory]
    [InlineData(59, false)]
    [InlineData(60, true)]
    [InlineData(61, true)]
    public async Task GraceUsesActualInvoiceExpiryAndRetainsUnresolvedHistory(double expiredMinutes, bool allowed)
    {
        var (store, attempt) = await Seed(expiredMinutes: expiredMinutes);
        var guard = Guard();
        var status = await guard.GetResetStatusAsync(store);
        Assert.Equal(allowed, status.CanOverride);
        async Task Reset() => await guard.ResetAsync(store, true, true, resetAnyway: true, acceptManualAccounting: true, expectedAttempts: status.Confirmation);
        if (!allowed) { await Assert.ThrowsAsync<InvalidOperationException>(Reset); return; }
        await Reset();
        await using var db = database.CreateDbContext();
        var saved = await db.PaymentAttempts.FindAsync(attempt.Id);
        Assert.Equal(FlowAttemptState.ManualReconciliationRequired, saved!.State);
        Assert.Equal(attempt.CreationRequest, saved.CreationRequest);
        Assert.Equal(attempt.InvoiceId, saved.InvoiceId);
        Assert.Equal(attempt.FlowId, saved.FlowId);
        Assert.Null(saved.SettlementTransactionId);
        await using var host = database.Stores.CreateContext();
        var row = (await host.Stores.FindAsync(store))!;
        var blank = handler.ParsePaymentMethodConfig(row.GetPaymentMethodConfig(handler.PaymentMethodId)!);
        Assert.True(blank.UseBaseSepoliaTestnet);
        Assert.Empty(blank.ApiCredential);
        Assert.Empty(blank.WebhookSecret);
        Assert.Null(row.GetPaymentMethodConfig(handler.PaymentMethodId, onlyEnabled: true));
        Assert.Equal("Expired", (await host.Invoices.FindAsync(attempt.InvoiceId))!.Status);
        // A delayed creator cannot restore automatic reconciliation or payer URLs.
        attempt.State = FlowAttemptState.Created;
        await new FlowPaymentAttemptRepository(database).UpdateAsync(attempt);
        var repository = new FlowPaymentAttemptRepository(database);
        Assert.Equal(FlowAttemptState.ManualReconciliationRequired, (await repository.GetByFlowIdAsync(store, attempt.FlowId!))!.State);
        // Reopening an invoice must not create a second payment over unresolved history.
        var payments = new FlowPaymentService(repository, new FakeFlowApiClient(), new FakeTimeProvider(Now));
        await Assert.ThrowsAsync<FlowPaymentCreationException>(() => payments.CreateOrGetPaymentLinkAsync(
            store, attempt.InvoiceId, 25m, Now.AddHours(1), TestData.Config()));
    }

    [Theory]
    [InlineData(FlowAttemptState.Creating)]
    [InlineData(FlowAttemptState.Uncertain)]
    [InlineData(FlowAttemptState.Created)]
    public async Task MissingFlowIdDoesNotPreventExplicitManualReset(FlowAttemptState state)
    {
        var (store, attempt) = await Seed(state, hasFlowId: false);
        var guard = Guard();
        var status = await guard.GetResetStatusAsync(store);
        await guard.ResetAsync(store, true, true, resetAnyway: true, acceptManualAccounting: true, expectedAttempts: status.Confirmation);
        await using var db = database.CreateDbContext();
        Assert.Equal(FlowAttemptState.ManualReconciliationRequired, (await db.PaymentAttempts.FindAsync(attempt.Id))!.State);
    }

    [Theory]
    [InlineData("New")]
    [InlineData("Processing")]
    [InlineData("Settled")]
    public async Task OldAttemptDeadlineDoesNotOverrideUnexpiredInvoice(string invoiceStatus)
    {
        var (store, _) = await Seed(invoiceStatus: invoiceStatus);
        var guard = Guard();
        var status = await guard.GetResetStatusAsync(store);
        Assert.False(status.CanOverride);
        await Assert.ThrowsAsync<InvalidOperationException>(() => guard.ResetAsync(store, true, true,
            resetAnyway: true, acceptManualAccounting: true, expectedAttempts: status.Confirmation));
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task BothConfirmationsAndExactDisplayedAttemptSetAreRequired(bool confirmed, bool manual, bool matching)
    {
        var (store, _) = await Seed();
        var guard = Guard();
        var status = await guard.GetResetStatusAsync(store);
        await Assert.ThrowsAsync<InvalidOperationException>(() => guard.ResetAsync(store, true, confirmed,
            resetAnyway: true, acceptManualAccounting: manual, expectedAttempts: matching ? status.Confirmation : "stale"));
    }

    [Fact]
    public async Task NewAttemptAndUnresolvedOutgoingTransferCannotBeBypassed()
    {
        var (store, attempt) = await Seed();
        var guard = Guard();
        var status = await guard.GetResetStatusAsync(store);
        await using (var db = database.CreateDbContext())
        {
            db.PaymentAttempts.Add(new FlowPaymentAttempt { Id = Guid.NewGuid().ToString("N"), StoreId = store,
                InvoiceId = attempt.InvoiceId, AttemptNumber = 2, State = FlowAttemptState.Uncertain,
                CreatedAt = Now, ExpiresAt = Now.AddHours(1), RequestedUsd = 25m, CreationRequest = attempt.CreationRequest,
                ApiEndpoint = attempt.ApiEndpoint, EnvironmentId = attempt.EnvironmentId });
            await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => guard.ResetAsync(store, true, true,
            resetAnyway: true, acceptManualAccounting: true, expectedAttempts: status.Confirmation));
        status = await guard.GetResetStatusAsync(store);
        Assert.False(status.CanOverride);
        await using (var host = database.Stores.CreateContext())
        {
            host.StoreSettings.Add(new StoreSettingData { StoreId = store, Name = "Fireblocks.VaultSweeps", Value = "{\"Records\":[{\"State\":\"Unknown\"}]}" });
            await host.SaveChangesAsync();
        }
        status = await guard.GetResetStatusAsync(store);
        Assert.Contains("legacy transfer", status.LegacyBlocker);
        await Assert.ThrowsAsync<InvalidOperationException>(() => guard.ResetAsync(store, true, true,
            resetAnyway: true, acceptManualAccounting: true, expectedAttempts: status.Confirmation));
    }

    [Theory]
    [InlineData("expired", "none", null, true)]
    [InlineData("cancelled", "none", null, true)]
    [InlineData("expired", "none", "source-tx", false)]
    [InlineData("expired", "settling", null, false)]
    [InlineData("source_confirmed", "settling", "source-tx", false)]
    [InlineData("abandoned", "none", null, false)]
    public async Task AuthenticatedProviderReadReleasesOnlyConfirmedUnfundedTerminalAttempt(string execution, string settlement, string? tx, bool terminal)
    {
        var (store, attempt) = await Seed();
        var request = JsonSerializer.Deserialize<FlowPaymentLinkRequest>(attempt.CreationRequest)!;
        var wire = new DynamicFlowResponse { Id = attempt.FlowId, Mode = "payment", ExecutionState = execution,
            SettlementState = settlement, Memo = request.Memo, SettlementConfig = request.SettlementConfig,
            DestinationConfig = request.DestinationConfig, TxHash = tx };
        var client = new FlowApiClient(new HttpClient(new ReadHandler(JsonSerializer.Serialize(wire))));
        var recorder = new FakePaymentRecorder();
        var guard = Guard();
        var service = new FlowReconciliationService(new FlowPaymentAttemptRepository(database), new FakeConfigurations(TestData.Config()),
            client, recorder, new FakeTimeProvider(Now), NullLogger<FlowReconciliationService>.Instance, guard, new FakeReceiptVerifier());
        await service.ReconcileAsync(store, attempt.FlowId!);
        var status = await guard.GetResetStatusAsync(store);
        Assert.Empty(recorder.Payments);
        if (terminal)
        {
            Assert.Empty(status.Attempts);
            await guard.ResetAsync(store, true, true); // no grace/override required
        }
        else
        {
            Assert.Single(status.Attempts);
            Assert.Contains("settlement " + settlement, status.Attempts[0].Evidence);
            await Assert.ThrowsAsync<InvalidOperationException>(() => guard.ResetAsync(store, true, true));
            await guard.ResetAsync(store, true, true, resetAnyway: true, acceptManualAccounting: true, expectedAttempts: status.Confirmation);
            await service.ReconcileAsync(store, attempt.FlowId!);
            Assert.Empty(recorder.Payments); // automatic credit remains disabled for unresolved history
        }
    }

    [Fact]
    public async Task ReservedSettlementSurvivesManualResetWithoutBecomingPaidOrFailed()
    {
        var (store, attempt) = await Seed();
        var repo = new FlowPaymentAttemptRepository(database);
        attempt.SettlementTransactionId = "settlement-reserved";
        attempt.SettlementAmountAtomic = "25000000";
        attempt.SettlementAmount = 25m;
        Assert.True(await repo.ReserveSettlementAsync(attempt, FakeReceiptVerifier.ReservationProof(attempt)));
        var status = await Guard().GetResetStatusAsync(store);
        Assert.Contains("reserved", status.Attempts[0].Evidence);
        await Guard().ResetAsync(store, true, true, resetAnyway: true, acceptManualAccounting: true, expectedAttempts: status.Confirmation);
        var saved = (await repo.GetByFlowIdAsync(store, attempt.FlowId!))!;
        Assert.Equal(FlowAttemptState.ManualReconciliationRequired, saved.State);
        Assert.Equal(attempt.SettlementTransactionId, saved.SettlementTransactionId);
        Assert.Equal(attempt.SettlementAmountAtomic, saved.SettlementAmountAtomic);
        Assert.False(await repo.ReserveSettlementAsync(attempt, FakeReceiptVerifier.ReservationProof(attempt)));
    }

    [Fact]
    public async Task WrongStoreInvoiceAndMissingInvoiceNeverQualify()
    {
        var (store, attempt) = await Seed();
        var (_, other) = await Seed();
        await using var db = database.CreateDbContext();
        var saved = (await db.PaymentAttempts.FindAsync(attempt.Id))!;
        saved.InvoiceId = other.InvoiceId;
        await db.SaveChangesAsync();
        Assert.False((await Guard().GetResetStatusAsync(store)).CanOverride);
        saved.InvoiceId = "missing-invoice";
        await db.SaveChangesAsync();
        var status = await Guard().GetResetStatusAsync(store);
        Assert.False(status.CanOverride);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Guard().ResetAsync(store, true, true,
            resetAnyway: true, acceptManualAccounting: true, expectedAttempts: status.Confirmation));
    }

    [Fact]
    public async Task InvalidOldCredentialDoesNotPreventExplicitManualReset()
    {
        var (store, attempt) = await Seed();
        var recorder = new FakePaymentRecorder();
        var client = new FakeFlowApiClient { FlowHandler = _ => throw new FlowApiException("Credential rejected", true, HttpStatusCode.Unauthorized) };
        var service = new FlowReconciliationService(new FlowPaymentAttemptRepository(database), new FakeConfigurations(TestData.Config()),
            client, recorder, new FakeTimeProvider(Now), NullLogger<FlowReconciliationService>.Instance, Guard(), new FakeReceiptVerifier());
        await service.ReconcileAsync(store, attempt.FlowId!);
        var status = await Guard().GetResetStatusAsync(store);
        Assert.Single(status.Attempts);
        await Guard().ResetAsync(store, true, true, resetAnyway: true, acceptManualAccounting: true, expectedAttempts: status.Confirmation);
        Assert.Empty(recorder.Payments);
    }

    [Fact]
    public async Task ResetWaitsForInFlightReconciliationAndRetiresOnlyAfterItFinishes()
    {
        var (store, attempt) = await Seed();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<FlowSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeFlowApiClient { FlowHandler = _ => { entered.SetResult(); return release.Task; } };
        var recorder = new FakePaymentRecorder();
        var service = new FlowReconciliationService(new FlowPaymentAttemptRepository(database), new FakeConfigurations(TestData.Config()),
            client, recorder, new FakeTimeProvider(Now), NullLogger<FlowReconciliationService>.Instance, Guard(), new FakeReceiptVerifier());
        var poll = service.ReconcileAsync(store, attempt.FlowId!);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var status = await Guard().GetResetStatusAsync(store);
        var reset = Guard().ResetAsync(store, true, true, resetAnyway: true, acceptManualAccounting: true, expectedAttempts: status.Confirmation);
        try
        {
            await Task.Delay(100);
            Assert.False(reset.IsCompleted);
        }
        finally { release.SetResult(new FlowSnapshot { Id = "wrong-binding" }); }
        await poll;
        await reset;
        await service.ReconcileAsync(store, attempt.FlowId!);
        Assert.Empty(recorder.Payments);
        Assert.Equal(FlowAttemptState.ManualReconciliationRequired,
            (await new FlowPaymentAttemptRepository(database).GetByFlowIdAsync(store, attempt.FlowId!))!.State);
    }

    [Fact]
    public async Task ExpiryStatusIsRecheckedAfterWaitingForAdmission()
    {
        var (store, attempt) = await Seed();
        var guard = Guard();
        var status = await guard.GetResetStatusAsync(store);
        var lease = await Guard().LockAsync(store);
        var reset = guard.ResetAsync(store, true, true, resetAnyway: true, acceptManualAccounting: true, expectedAttempts: status.Confirmation);
        await using (var host = database.Stores.CreateContext())
        {
            var invoice = (await host.Invoices.FindAsync(attempt.InvoiceId))!;
            invoice.Status = "Processing";
            await host.SaveChangesAsync();
        }
        await lease.DisposeAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => reset);
    }

    private sealed class FakeConfigurations(FireblocksStoreConfig config) : IFlowStoreConfigurationProvider
    {
        public Task<FireblocksStoreConfig?> GetAsync(string storeId, CancellationToken cancellationToken = default) =>
            Task.FromResult<FireblocksStoreConfig?>(config);
    }

    private sealed class FakePaymentRecorder : IFlowPaymentRecorder
    {
        public List<FlowSettlementEvidence> Payments { get; } = [];
        public Task<FlowPaymentRecordResult> RecordAsync(FlowPaymentAttempt attempt, FlowSettlementEvidence evidence, SolanaReceiptProof? proof, CancellationToken cancellationToken = default)
        {
            Payments.Add(evidence);
            return Task.FromResult(FlowPaymentRecordResult.Recorded);
        }
    }

    private sealed class ReadHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Contains("/server/", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
