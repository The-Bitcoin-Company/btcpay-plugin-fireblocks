using BTCPayServer.Events;
using BTCPayServer.Plugins.Fireblocks.Flow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public sealed class ReceiptPublicationIntegrationTests(ReceiptWebhookDatabase fixture) : IClassFixture<ReceiptWebhookDatabase>
{
    private ResetDatabase Database => fixture.Database;

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task PollingAndInboundReconciliationPublishCommittedPendingHeldAndVerifiedThroughNativePipeline(bool inbound)
    {
        await using var s = await FlowReceiptIntegrationTests.ReceiptScenario.Create(Database);
        await using var h = await ReceiptWebhookHarness.ForInvoice(Database, s.Attempt.StoreId, s.Attempt.InvoiceId, s.Events);
        var webhook = await h.Subscribe(h.StoreId);
        var invoiceEvents = new List<string>(); using var sub = s.Events.Subscribe<InvoiceEvent>(e => invoiceEvents.Add(e.Name));
        var changes = new List<FlowReceiptVerificationChanged>(); using var receipts = s.Events.Subscribe<FlowReceiptVerificationChanged>(changes.Add);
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
        Assert.Equal(new[] { "AwaitingProvider", "NotFinalized", "AmountMismatch", "FinalizedReceipt" }, changes.Select(n => n.Receipt.Reason));
        Assert.Equal(4, changes.Select(n => n.Receipt.Revision).Distinct().Count());
        foreach (var change in changes)
        {
            var request = await h.Read(); ReceiptWebhookHarness.AssertSignature(request);
            var json = JObject.Parse(request.Body);
            Assert.Equal(s.Attempt.Id, json["receipt"]!["attemptId"]!.Value<string>());
            Assert.Equal(s.Attempt.InvoiceId, json.Value<string>("invoiceId")); Assert.Equal(s.Attempt.StoreId, json.Value<string>("storeId"));
            Assert.Equal(change.Receipt.Revision, json["receipt"]!["revision"]!.Value<long>());
            await h.WaitForHistory(webhook, json.Value<string>("deliveryId")!);
        }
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
        await using var h = await ReceiptWebhookHarness.ForInvoice(Database, s.Attempt.StoreId, s.Attempt.InvoiceId, s.Events);
        var webhook = await h.Subscribe(h.StoreId);
        var invoiceEvents = 0; using var sub = s.Events.Subscribe<InvoiceEvent>(_ => invoiceEvents++);
        await s.Notify(s.Service(s.Verifier()));
        var held = await s.Current(); Assert.Equal(ReceiptReason.OverpaymentReview, held.VerificationReason);
        Assert.Null(held.SettlementTransactionId); await s.AssertNoPayment();
        var reasons = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var json = JObject.Parse((await h.Read()).Body); reasons.Add(json["receipt"]!["reason"]!.Value<string>()!);
            if (json["receipt"]!["state"]!.Value<string>() == "held")
                Assert.Equal("110100000", json["receipt"]!["verifiedAmountAtomic"]!.Value<string>());
            await h.WaitForHistory(webhook, json.Value<string>("deliveryId")!);
        }
        Assert.Equal(new[] { "AwaitingProvider", "OverpaymentReview" }, reasons);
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
        await h.Provider.WaitForPendingEventsAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(h.Requests.TryRead(out _)); await s.AssertNoPayment(); Assert.Equal(0, invoiceEvents);
    }

    [Fact]
    public async Task PublicationFailureDoesNotPreventOrDuplicateVerifiedPaymentAccounting()
    {
        await using var s = await FlowReceiptIntegrationTests.ReceiptScenario.Create(Database);
        var failure = new FlowReceiptNotificationTests.FailingPublicationLogger(); s.Events.Logs.Events = failure;
        var invoiceEvents = new List<string>(); using var sub = s.Events.Subscribe<InvoiceEvent>(e => invoiceEvents.Add(e.Name));
        await s.Notify(s.Service(s.Verifier())); await s.Notify(s.Service(s.Verifier()));
        var current = await s.Current();
        Assert.Equal(ReceiptVerificationState.Verified, current.VerificationState);
        Assert.Equal(2, failure.Calls); // committed candidate and proof, neither retried by publication failure
        Assert.Single(invoiceEvents, e => e == InvoiceEvent.ReceivedPayment); Assert.Single(invoiceEvents, e => e == InvoiceEvent.PaymentSettled);
        await using var host = Database.Stores.CreateContext();
        Assert.Single(await host.Payments.Where(p => p.InvoiceDataId == s.Attempt.InvoiceId).ToArrayAsync());
    }

    [Fact]
    public async Task StartupReconciliationWaitsUntilNativeSubscribersAreReady()
    {
        await using var s = await FlowReceiptIntegrationTests.ReceiptScenario.Create(Database);
        using var lifetime = new TestHostApplicationLifetime();
        var repair = new NoRepair();
        var reconciliation = new ReconcileOnce(() => s.Service(new Observation(new(ReceiptVerificationState.Pending, ReceiptReason.NotFinalized)))
            .ReconcileAsync(s.Attempt.StoreId, s.Attempt.FlowId!));
        using var worker = new FlowReconciliationHostedService(reconciliation, repair, NullLogger<FlowReconciliationHostedService>.Instance,
            lifetime, TimeSpan.FromHours(1));
        await worker.StartAsync(default);
        try
        {
            await lifetime.WaitingForStart.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, repair.Calls); Assert.False(reconciliation.Completed.Task.IsCompleted);
            Assert.Null((await s.Current()).VerificationObservedAt);
            await using var h = await ReceiptWebhookHarness.ForInvoice(Database, s.Attempt.StoreId, s.Attempt.InvoiceId, s.Events);
            var webhook = await h.Subscribe(h.StoreId);
            lifetime.Start();
            await reconciliation.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10)); Assert.Equal(1, repair.Calls);
            for (var i = 0; i < 2; i++)
            {
                var json = JObject.Parse((await h.Read()).Body);
                await h.WaitForHistory(webhook, json.Value<string>("deliveryId")!);
            }
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task RestartAndUnchangedStartupPollDoNotCompensateForLostNativePublication()
    {
        await using var s = await FlowReceiptIntegrationTests.ReceiptScenario.Create(Database);
        var verifier = new Observation(new(ReceiptVerificationState.Pending, ReceiptReason.NotFinalized));
        // No native subscriber exists: like other native events, these committed
        // publications are not retained for a future subscription or restart.
        await s.Notify(s.Service(verifier));
        var before = await s.Current(); await s.AssertNoPayment();
        await using var h = await ReceiptWebhookHarness.ForInvoice(Database, s.Attempt.StoreId, s.Attempt.InvoiceId, s.Events);
        await h.Subscribe(h.StoreId);
        using var lifetime = new TestHostApplicationLifetime(); lifetime.Start();
        var reconciliation = new ReconcileOnce(() => s.Service(verifier).ReconcileAsync(s.Attempt.StoreId, s.Attempt.FlowId!));
        using var worker = new FlowReconciliationHostedService(reconciliation, new NoRepair(), NullLogger<FlowReconciliationHostedService>.Instance,
            lifetime, TimeSpan.FromHours(1));
        await worker.StartAsync(default);
        try { await reconciliation.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { await worker.StopAsync(default); }
        await h.Provider.WaitForPendingEventsAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(before.VerificationRevision, (await s.Current()).VerificationRevision); Assert.False(h.Requests.TryRead(out _));
        await s.AssertNoPayment();
    }

    [Fact]
    public async Task WorkerCanStopBeforeApplicationStartedWithoutPublishing()
    {
        using var lifetime = new TestHostApplicationLifetime();
        var repair = new NoRepair(); var reconciliation = new ReconcileOnce(() => Task.CompletedTask);
        using var worker = new FlowReconciliationHostedService(reconciliation, repair, NullLogger<FlowReconciliationHostedService>.Instance, lifetime);
        await worker.StartAsync(default);
        await lifetime.WaitingForStart.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, repair.Calls); Assert.False(reconciliation.Completed.Task.IsCompleted);
    }

    private sealed class ReconcileOnce(Func<Task> reconcile) : IFlowReconciliationService
    {
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task ReconcileAsync(string storeId, string flowId, CancellationToken ct = default) => ReconcileOutstandingAsync(ct);
        public async Task ReconcileOutstandingAsync(CancellationToken ct = default)
        { await reconcile(); Completed.TrySetResult(); }
    }
    private sealed class NoRepair : IFlowInvoiceRecoveryService
    {
        public int Calls { get; private set; }
        public Task RepairRecordedSettlementsAsync(CancellationToken ct = default) { Calls++; return Task.CompletedTask; }
    }
    private sealed class Observation(SolanaReceiptObservation observation) : ISolanaReceiptVerifier
    {
        public ReceiptReason? ConfigurationError => null;
        public Task<SolanaReceiptObservation> VerifyAsync(SolanaReceiptRequest request, CancellationToken ct = default) => Task.FromResult(observation);
    }
}
