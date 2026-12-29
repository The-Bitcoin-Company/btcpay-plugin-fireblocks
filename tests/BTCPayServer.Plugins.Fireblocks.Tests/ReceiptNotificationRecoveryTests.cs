using System.Text.Json;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using BTCPayServer.Plugins.Webhooks.HostedServices;
using BTCPayServer.Services.Invoices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public sealed class ReceiptNotificationRecoveryTests(ReceiptWebhookDatabase fixture) : IClassFixture<ReceiptWebhookDatabase>
{
    private ResetDatabase Database => fixture.Database;
    private FlowReceiptNotificationDispatcher Dispatcher(ReceiptWebhookHarness h, TimeProvider clock) =>
        new(Database, h.Events, h.Sender, new InvoiceRepository(Database.Stores, h.Events), clock,
            NullLogger<FlowReceiptNotificationDispatcher>.Instance);

    private async Task<FlowReceiptNotification> Seed(ReceiptWebhookHarness h, long revision = 1)
    {
        var item = new FlowReceiptNotification { StoreId = h.StoreId, InvoiceId = h.InvoiceId, AttemptId = "a-" + h.InvoiceId,
            Revision = revision, CreatedAt = DateTimeOffset.UtcNow,
            Receipt = JsonSerializer.Serialize(new FlowReceiptVerificationResult("a-" + h.InvoiceId, "pending", "NotFinalized",
                ReceiptFixture.Now, revision, "18446744073709551615", null, ReceiptFixture.Now.AddMinutes(1))) };
        await using var db = Database.CreateDbContext(); db.ReceiptNotifications.Add(item); await db.SaveChangesAsync();
        return item;
    }

    [Fact]
    public async Task CommitBeforeNativeEnqueueSurvivesRestartAndConfirmsHistoryWithoutReplayingAccounting()
    {
        await using var h = await ReceiptWebhookHarness.Create(Database);
        var webhook = await h.Subscribe(h.StoreId); var item = await Seed(h);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddSeconds(1));
        await h.Provider.StopAsync(default); // native subscriber unavailable: Publish is not an acknowledgement
        var receiptEvents = 0; var invoiceEvents = 0;
        using var published = h.Events.Subscribe<FlowReceiptVerificationChanged>(_ => receiptEvents++);
        using var accounting = h.Events.Subscribe<InvoiceEvent>(_ => invoiceEvents++);
        await Dispatcher(h, clock).DispatchAsync();
        Assert.Equal(1, receiptEvents); Assert.False(h.Requests.TryRead(out _));
        await using var db = Database.CreateDbContext();
        var pending = await db.ReceiptNotifications.AsNoTracking().SingleAsync(n => n.AttemptId == item.AttemptId);
        Assert.NotNull(pending.WebhookIds); Assert.NotNull(pending.NextDispatchAt);
        await Dispatcher(h, clock).DispatchAsync(); Assert.Equal(1, receiptEvents); // bounded replay delay

        var restarted = new WebhookProviderHostedService(h.Events, Database.Stores, [new FlowReceiptWebhookProvider()], h.Sender,
            NullLogger<WebhookProviderHostedService>.Instance);
        await restarted.StartAsync(default);
        try
        {
            clock.Advance(FlowReceiptNotificationDispatcher.ReplayDelay);
            await Dispatcher(h, clock).DispatchAsync();
            var request = await h.Read(); ReceiptWebhookHarness.AssertSignature(request);
            var json = JObject.Parse(request.Body);
            Assert.Equal(item.Revision, json["receipt"]!["revision"]!.Value<long>());
            await h.WaitForHistory(webhook, json.Value<string>("deliveryId")!);
            // Crash after native history but before plugin acknowledgement: a new
            // dispatcher confirms the same tuple instead of generating a transition.
            clock.Advance(FlowReceiptNotificationDispatcher.ReplayDelay);
            await Dispatcher(h, clock).DispatchAsync();
            Assert.False(await db.ReceiptNotifications.AnyAsync(n => n.AttemptId == item.AttemptId));
            Assert.Equal(2, receiptEvents); Assert.False(h.Requests.TryRead(out _)); Assert.Equal(0, invoiceEvents);
            await using var host = Database.Stores.CreateContext();
            Assert.False(await host.Payments.AnyAsync(p => p.InvoiceDataId == h.InvoiceId));
        }
        finally { await restarted.StopAsync(default); }
    }

    [Fact]
    public async Task ConcurrentDispatchersClaimOnceAndOnlyCompleteMatchingAttemptRevision()
    {
        await using var h = await ReceiptWebhookHarness.Create(Database);
        var webhook = await h.Subscribe(h.StoreId); var item = await Seed(h, revision: 3);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddSeconds(1));
        // A persisted old revision for the same invoice is not handoff evidence.
        h.Publish(new(item.AttemptId, "held", "AmountMismatch", ReceiptFixture.Now, 2, "1", "0", null));
        var older = JObject.Parse((await h.Read()).Body);
        await h.WaitForHistory(webhook, older.Value<string>("deliveryId")!);
        var published = 0; using var sub = h.Events.Subscribe<FlowReceiptVerificationChanged>(_ => Interlocked.Increment(ref published));
        await Task.WhenAll(Dispatcher(h, clock).DispatchAsync(), Dispatcher(h, clock).DispatchAsync());
        var request = await h.Read(); var json = JObject.Parse(request.Body);
        Assert.Equal(3, json["receipt"]!["revision"]!.Value<long>()); Assert.Equal(1, published);
        await h.WaitForHistory(webhook, json.Value<string>("deliveryId")!);
        clock.Advance(FlowReceiptNotificationDispatcher.ReplayDelay);
        await Dispatcher(h, clock).DispatchAsync(); Assert.Equal(1, published);
        await using var db = Database.CreateDbContext();
        Assert.False(await db.ReceiptNotifications.AnyAsync(n => n.AttemptId == item.AttemptId));
    }

    [Fact]
    public async Task NativeSendHistoryGapCanReplaySameLogicalIdentityButNeverAccounting()
    {
        var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = await ReceiptWebhookHarness.Create(Database, responseGate: response.Task);
        var webhook = await h.Subscribe(h.StoreId); var item = await Seed(h);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddSeconds(1));
        var invoiceEvents = 0; using var accounting = h.Events.Subscribe<InvoiceEvent>(_ => invoiceEvents++);
        try
        {
            await Dispatcher(h, clock).DispatchAsync();
            var first = JObject.Parse((await h.Read()).Body);
            Assert.Null(await h.Stores.GetWebhookDelivery(h.StoreId, webhook, first.Value<string>("deliveryId")!));
            // HTTP has been received, but native history is not persisted yet.
            clock.Advance(FlowReceiptNotificationDispatcher.ReplayDelay);
            await Dispatcher(h, clock).DispatchAsync();
            response.SetResult();
            var replay = JObject.Parse((await h.Read()).Body);
            Assert.NotEqual(first.Value<string>("deliveryId"), replay.Value<string>("deliveryId"));
            Assert.True(JToken.DeepEquals(first["receipt"], replay["receipt"]));
            await h.WaitForHistory(webhook, first.Value<string>("deliveryId")!);
            await h.WaitForHistory(webhook, replay.Value<string>("deliveryId")!);
            clock.Advance(FlowReceiptNotificationDispatcher.ReplayDelay);
            await Dispatcher(h, clock).DispatchAsync();
            await using var db = Database.CreateDbContext();
            Assert.False(await db.ReceiptNotifications.AnyAsync(n => n.AttemptId == item.AttemptId));
            Assert.Equal(0, invoiceEvents);
        }
        finally { response.TrySetResult(); }
    }

    [Fact]
    public async Task NativeFailedAttemptHistoryCompletesHandoffWithoutReplayingPaymentOrHttpPolicy()
    {
        await using var h = await ReceiptWebhookHarness.Create(Database, failFirst: true);
        var webhook = await h.Subscribe(h.StoreId, everything: true); var item = await Seed(h);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddSeconds(1));
        await Dispatcher(h, clock).DispatchAsync();
        var first = JObject.Parse((await h.Read()).Body);
        var history = await h.WaitForHistory(webhook, first.Value<string>("deliveryId")!);
        Assert.Equal(500, history.GetBlob()!.HttpCode);
        clock.Advance(FlowReceiptNotificationDispatcher.ReplayDelay);
        await Dispatcher(h, clock).DispatchAsync();
        await using var db = Database.CreateDbContext();
        Assert.False(await db.ReceiptNotifications.AnyAsync(n => n.AttemptId == item.AttemptId));
        Assert.False(h.Requests.TryRead(out _)); // native retries are disabled, not replaced by a custom retry policy
        await using var host = Database.Stores.CreateContext();
        Assert.False(await host.Payments.AnyAsync(p => p.InvoiceDataId == h.InvoiceId));
    }

    [Fact]
    public async Task UnsubscribedAndRemovedSubscriptionsDoNotCreateHistoricalBackfill()
    {
        await using var h = await ReceiptWebhookHarness.Create(Database);
        var item = await Seed(h); var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddSeconds(1));
        await Dispatcher(h, clock).DispatchAsync();
        var webhook = await h.Subscribe(h.StoreId);
        await Dispatcher(h, clock).DispatchAsync(); Assert.False(h.Requests.TryRead(out _));
        await using var db = Database.CreateDbContext(); Assert.False(await db.ReceiptNotifications.AnyAsync(n => n.AttemptId == item.AttemptId));
        var second = await Seed(h, 2);
        await h.Provider.StopAsync(default);
        await Dispatcher(h, clock).DispatchAsync();
        await h.Stores.DeleteWebhook(h.StoreId, webhook);
        clock.Advance(FlowReceiptNotificationDispatcher.ReplayDelay);
        await Dispatcher(h, clock).DispatchAsync();
        Assert.False(await db.ReceiptNotifications.AnyAsync(n => n.AttemptId == second.AttemptId));
    }

    [Fact]
    public async Task ExistingWorkerDrainsNotificationsEvenWhenReconciliationPassFails()
    {
        await using var h = await ReceiptWebhookHarness.Create(Database);
        var webhook = await h.Subscribe(h.StoreId); await Seed(h);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddSeconds(1));
        using var worker = new FlowReconciliationHostedService(new UnavailableReconciliation(), new NoRepair(),
            NullLogger<FlowReconciliationHostedService>.Instance, TimeSpan.FromMilliseconds(50), Dispatcher(h, clock));
        await worker.StartAsync(default);
        try
        {
            var json = JObject.Parse((await h.Read()).Body);
            await h.WaitForHistory(webhook, json.Value<string>("deliveryId")!);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task RecoveryWindowIsBoundedAndExpiredSafeSnapshotIsRetainedWithoutSending()
    {
        await using var h = await ReceiptWebhookHarness.Create(Database);
        await h.Subscribe(h.StoreId); var item = await Seed(h);
        var clock = new FakeTimeProvider(item.CreatedAt + FlowReceiptNotificationDispatcher.RecoveryWindow);
        await Dispatcher(h, clock).DispatchAsync();
        await using var db = Database.CreateDbContext();
        var expired = await db.ReceiptNotifications.AsNoTracking().SingleAsync(n => n.AttemptId == item.AttemptId);
        Assert.Equal(clock.GetUtcNow().Ticks / 10, expired.AbandonedAt!.Value.Ticks / 10); // PostgreSQL microseconds
        Assert.Equal(item.Receipt, expired.Receipt);
        clock.Advance(TimeSpan.FromDays(1)); await Dispatcher(h, clock).DispatchAsync();
        Assert.False(h.Requests.TryRead(out _));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task PollingAndInboundReconciliationPublishPendingHeldAndVerifiedOnlyAfterCommit(bool inbound)
    {
        await using var s = await FlowReceiptIntegrationTests.ReceiptScenario.Create(Database);
        await using var h = await ReceiptWebhookHarness.ForInvoice(Database, s.Attempt.StoreId, s.Attempt.InvoiceId);
        var webhook = await h.Subscribe(h.StoreId);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddSeconds(1));
        var invoiceEvents = new List<string>(); using var sub = s.Events.Subscribe<InvoiceEvent>(e => invoiceEvents.Add(e.Name));
        async Task Reconcile(ISolanaReceiptVerifier verifier)
        {
            var service = s.Service(verifier);
            if (inbound) await s.Notify(service);
            else await service.ReconcileAsync(s.Attempt.StoreId, s.Attempt.FlowId!);
        }
        await Reconcile(new Observation(new(ReceiptVerificationState.Pending, ReceiptReason.NotFinalized)));
        await s.AssertNoPayment(); Assert.Empty(invoiceEvents);
        await Reconcile(new Observation(new(ReceiptVerificationState.Pending, ReceiptReason.NotFinalized)));
        await Reconcile(new Observation(new(ReceiptVerificationState.Held, ReceiptReason.AmountMismatch, "0")));
        await s.AssertNoPayment(); Assert.Empty(invoiceEvents);
        await Reconcile(new Observation(new(ReceiptVerificationState.Held, ReceiptReason.AmountMismatch, "0")));
        await Reconcile(s.Verifier()); await Reconcile(s.Verifier());
        await using var db = Database.CreateDbContext();
        var snapshots = await db.ReceiptNotifications.AsNoTracking().Where(n => n.AttemptId == s.Attempt.Id).OrderBy(n => n.Revision).ToArrayAsync();
        Assert.Equal(new[] { "AwaitingProvider", "NotFinalized", "AmountMismatch", "FinalizedReceipt" }, snapshots.Select(n =>
            JsonSerializer.Deserialize<FlowReceiptVerificationResult>(n.Receipt)!.Reason));
        Assert.Equal(4, snapshots.Select(n => n.Revision).Distinct().Count());
        await Dispatcher(h, clock).DispatchAsync();
        var revisions = new HashSet<long>();
        foreach (var snapshot in snapshots)
        {
            var request = await h.Read(); ReceiptWebhookHarness.AssertSignature(request);
            var json = JObject.Parse(request.Body);
            Assert.Equal(s.Attempt.Id, json["receipt"]!["attemptId"]!.Value<string>());
            Assert.Equal(s.Attempt.InvoiceId, json.Value<string>("invoiceId")); Assert.Equal(s.Attempt.StoreId, json.Value<string>("storeId"));
            revisions.Add(json["receipt"]!["revision"]!.Value<long>());
            await h.WaitForHistory(webhook, json.Value<string>("deliveryId")!);
        }
        Assert.Equal(snapshots.Select(n => n.Revision).Order(), revisions.Order());
        clock.Advance(FlowReceiptNotificationDispatcher.ReplayDelay); await Dispatcher(h, clock).DispatchAsync();
        Assert.False(await db.ReceiptNotifications.AnyAsync(n => n.AttemptId == s.Attempt.Id));
        Assert.False(h.Requests.TryRead(out _));
        Assert.Single(invoiceEvents, e => e == InvoiceEvent.ReceivedPayment); Assert.Single(invoiceEvents, e => e == InvoiceEvent.PaymentSettled);
        await using var host = Database.Stores.CreateContext();
        Assert.Single(await host.Payments.Where(p => p.InvoiceDataId == s.Attempt.InvoiceId).ToArrayAsync());
    }

    [Theory]
    [InlineData("expired")] [InlineData("cancelled")] [InlineData("routing")]
    public async Task OverpaymentHoldWithoutPaymentNotifiesAndContradictoryReadsPreserveEvidenceWithoutSpam(string lifecycle)
    {
        await using var s = await FlowReceiptIntegrationTests.ReceiptScenario.Create(Database, amount: "110100000",
            invoiceUsd: 100m, merchantFee: true, feeBps: 10);
        await using var h = await ReceiptWebhookHarness.ForInvoice(Database, s.Attempt.StoreId, s.Attempt.InvoiceId);
        var webhook = await h.Subscribe(h.StoreId);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddSeconds(1));
        var invoiceEvents = 0; using var sub = s.Events.Subscribe<InvoiceEvent>(_ => invoiceEvents++);
        await s.Notify(s.Service(s.Verifier()));
        var held = await s.Current(); Assert.Equal(ReceiptReason.OverpaymentReview, held.VerificationReason);
        Assert.Null(held.SettlementTransactionId); await s.AssertNoPayment();
        await Dispatcher(h, clock).DispatchAsync();
        for (var i = 0; i < 2; i++)
        {
            var json = JObject.Parse((await h.Read()).Body);
            if (json["receipt"]!["state"]!.Value<string>() == "held")
            {
                Assert.Equal("OverpaymentReview", json["receipt"]!["reason"]!.Value<string>());
                Assert.Equal("110100000", json["receipt"]!["verifiedAmountAtomic"]!.Value<string>());
            }
            await h.WaitForHistory(webhook, json.Value<string>("deliveryId")!);
        }
        s.SnapshotMutation = node =>
        {
            node["status"] = lifecycle == "routing" ? "pending" : lifecycle;
            node["execution"]!["status"] = lifecycle == "routing" ? "source_confirmed" : lifecycle;
            node["settlement"] = new System.Text.Json.Nodes.JsonObject { ["status"] = lifecycle == "routing" ? "routing" : "none" };
        };
        await s.Notify(s.Service(s.Verifier())); await s.Notify(s.Service(s.Verifier()));
        var current = await s.Current();
        Assert.Equal(held.VerificationRevision, current.VerificationRevision);
        Assert.Equal(held.ReportedAmountAtomic, current.ReportedAmountAtomic); Assert.Equal(held.VerifiedAmountAtomic, current.VerifiedAmountAtomic);
        Assert.Equal(held.ReportedSignature, current.ReportedSignature); Assert.Equal(held.VerificationReason, current.VerificationReason);
        clock.Advance(FlowReceiptNotificationDispatcher.ReplayDelay); await Dispatcher(h, clock).DispatchAsync();
        Assert.False(h.Requests.TryRead(out _)); await s.AssertNoPayment(); Assert.Equal(0, invoiceEvents);
    }

    private sealed class UnavailableReconciliation : IFlowReconciliationService
    {
        public Task ReconcileAsync(string storeId, string flowId, CancellationToken ct = default) => throw new IOException("synthetic outage");
        public Task ReconcileOutstandingAsync(CancellationToken ct = default) => throw new IOException("synthetic outage");
    }
    private sealed class NoRepair : IFlowInvoiceRecoveryService
    { public Task RepairRecordedSettlementsAsync(CancellationToken ct = default) => Task.CompletedTask; }

    private sealed class Observation(SolanaReceiptObservation observation) : ISolanaReceiptVerifier
    {
        public ReceiptReason? ConfigurationError => null;
        public Task<SolanaReceiptObservation> VerifyAsync(SolanaReceiptRequest request, CancellationToken ct = default) => Task.FromResult(observation);
    }
}
