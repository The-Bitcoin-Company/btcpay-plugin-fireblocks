using System.Globalization;
using System.Data.Common;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using BTCPayServer;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Controllers;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using BTCPayServer.Plugins.Fireblocks.Payments;
using BTCPayServer.Rating;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public sealed class FlowReceiptIntegrationTests(ResetDatabase database) : IClassFixture<ResetDatabase>
{
    [Theory]
    [InlineData("outage")]
    [InlineData("finality")]
    [InlineData("network")]
    [InlineData("short")]
    [InlineData("ataCreation")]
    [InlineData("noSignature")]
    [InlineData("unconfigured")]
    [InlineData("token2022")]
    [InlineData("instructionAmount")]
    [InlineData("streamOutage")]
    public async Task UnverifiedWebhookAndPollPersistStatusWithZeroHostWritesOrEvents(string fault)
    {
        await using var scenario = await ReceiptScenario.Create(database);
        var events = new List<string>();
        using var subscription = scenario.Events.Subscribe<InvoiceEvent>(e => events.Add(e.Name));
        if (fault == "short") scenario.Transaction["meta"]!["postTokenBalances"]![1]!["uiTokenAmount"]!["amount"] = "24999999";
        if (fault == "ataCreation") scenario.Transaction["meta"]!["preTokenBalances"]!.AsArray().RemoveAt(1);
        if (fault == "noSignature") scenario.TransactionId = "";
        if (fault is "token2022" or "instructionAmount" or "unrelatedDelta") ReceiptFixture.MovementFault(scenario.Transaction, fault);
        var rpc = new ReceiptFixture.Rpc(scenario.Transaction, fault);
        var verifier = ReceiptFixture.Verifier(rpc, fault == "unconfigured" ? null : "https://rpc.example.test/private?key=never-log-this");
        var service = scenario.Service(verifier);
        await scenario.Notify(service);
        await service.ReconcileOutstandingAsync();
        await scenario.AssertNoPayment(); Assert.Empty(events);
        var attempt = await scenario.Current();
        Assert.Null(attempt.SettlementTransactionId); Assert.Null(attempt.ReceiptProof);
        Assert.NotNull(attempt.VerificationObservedAt); Assert.True(attempt.VerificationRevision > 0);
        Assert.NotEqual(ReceiptVerificationState.Verified, attempt.VerificationState);
        Assert.Equal("25000000", attempt.ReportedAmountAtomic);
        Assert.Equal(fault == "short" ? "24999999" : fault is "instructionAmount" or "unrelatedDelta" ? "25000000" : null, attempt.VerifiedAmountAtomic);
        Assert.DoesNotContain("never-log", JsonSerializer.Serialize(attempt));
        Assert.DoesNotContain("sensitive", JsonSerializer.Serialize(attempt));
        var second = scenario.Service(verifier);
        await second.ReconcileAsync(attempt.StoreId, attempt.FlowId!);
        Assert.Equal(attempt.VerificationRevision, (await scenario.Current()).VerificationRevision);
        await scenario.AssertNoPayment(); Assert.Empty(events);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AddressOnlyAndOptionalWalletDestinationsVerifyThenRecoverExactlyOnce(bool walletAddress, bool inner)
    {
        await using var scenario = await ReceiptScenario.Create(database, owner: walletAddress ? (byte)4 : (byte)3, inner: inner);
        var received = 0; var settled = 0;
        using var subscription = scenario.Events.Subscribe<InvoiceEvent>(e =>
        { if (e.Name == InvoiceEvent.ReceivedPayment) received++; if (e.Name == InvoiceEvent.PaymentSettled) settled++; });
        await scenario.Notify(scenario.Service(scenario.Verifier()));
        await scenario.Service(scenario.Verifier()).ReconcileOutstandingAsync();
        await scenario.Service(scenario.Verifier()).ReconcileAsync(scenario.Attempt.StoreId, scenario.Attempt.FlowId!);
        var persisted = await scenario.Current();
        Assert.Equal(FlowAttemptState.Settled, persisted.State);
        Assert.Equal(ReceiptVerificationState.Verified, persisted.VerificationState);
        Assert.Equal("25000000", persisted.VerifiedAmountAtomic);
        Assert.Equal(scenario.Attempt.CreationRequest, persisted.CreationRequest);
        await using var host = database.Stores.CreateContext();
        var payment = Assert.Single(await host.Payments.Where(p => p.InvoiceDataId == persisted.InvoiceId).ToArrayAsync());
        Assert.Equal(25m, payment.Amount); Assert.Equal("USDC", payment.Currency);
        Assert.Equal(ReceiptFixture.Now.AddMinutes(-1), payment.Created); // never provider-backdated
        Assert.NotNull(payment.GetBlob().GetDetails<FireblocksPaymentDetails>(scenario.Handler).ReceiptProof);
        Assert.Equal(1, received); Assert.Equal(1, settled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactReportedReceiptIsAcceptedWithOrWithoutImmutableFeeConfig(bool feeEnabled)
    {
        await using var scenario = await ReceiptScenario.Create(database, merchantFee: feeEnabled);
        var events = new List<string>();
        using var subscription = scenario.Events.Subscribe<InvoiceEvent>(e => events.Add(e.Name));
        await scenario.Service(scenario.Verifier()).ReconcileAsync(scenario.Attempt.StoreId, scenario.Attempt.FlowId!);
        var current = await scenario.Current();
        Assert.Equal(scenario.Attempt.CreationRequest, current.CreationRequest);
        Assert.Equal(FlowAttemptState.Settled, current.State);
        var proof = JsonSerializer.Deserialize<SolanaReceiptProof>(current.ReceiptProof!)!;
        Assert.Equal("25000000", proof.Gross); Assert.Equal("0", proof.AdditionalFee);
        Assert.True(proof.Matches(current, scenario.Evidence()));
        Assert.Single(events, e => e == InvoiceEvent.ReceivedPayment);
    }

    [Theory]
    [InlineData(false, "109999999", false)][InlineData(false, "110000000", true)][InlineData(false, "110000001", true)]
    [InlineData(true, "110099999", false)][InlineData(true, "110100000", true)][InlineData(true, "110100001", true)]
    public async Task GrossReviewBoundariesUseOriginalFeeEvenAfterSettingsChange(bool fee, string amount, bool review)
    {
        await using var scenario = await ReceiptScenario.Create(database, amount: amount, merchantFee: fee, invoiceUsd: 100m, feeBps: 10);
        var original = scenario.Attempt.CreationRequest;
        scenario.Config.MerchantFeeEnabled = !fee; scenario.Config.MerchantFeeBasisPoints = 20;
        await scenario.Service(scenario.Verifier()).ReconcileAsync(scenario.Attempt.StoreId, scenario.Attempt.FlowId!);
        var current = await scenario.Current();
        Assert.Equal(original, current.CreationRequest); Assert.Equal(amount, current.VerifiedAmountAtomic);
        if (review)
        {
            Assert.Equal(ReceiptReason.OverpaymentReview, current.VerificationReason); Assert.Null(current.SettlementTransactionId);
            await scenario.AssertNoPayment();
            ReserveFields(current, scenario.Evidence());
            var forged = FakeReceiptVerifier.Proof(current, scenario.Evidence());
            Assert.False(await scenario.Repository.ReserveSettlementAsync(current, forged));
            Assert.Equal(FlowPaymentRecordResult.Conflict, await scenario.Recorder.RecordAsync(current, scenario.Evidence() with { ReceivedAt = ReceiptFixture.Now }, forged));
        }
        else Assert.Equal(FlowAttemptState.Settled, current.State);
    }

    [Theory]
    [InlineData(false, false)][InlineData(true, false)][InlineData(false, true)][InlineData(true, true)]
    public async Task FeeInclusiveAndAdditionalFeeProofsSurviveReservationAndRecorderCrash(bool separateFee, bool afterInsertion)
    {
        await using var scenario = await ReceiptScenario.Create(database, amount: separateFee ? "25000000" : "25025000", merchantFee: true, inner: true, feeBps: 10);
        if (separateFee) RoutedReceiptFixture.AddFee(scenario.Transaction, 25000);
        await Assert.ThrowsAsync<IOException>(() => scenario.Service(scenario.Verifier(), new CrashRecorder(scenario.Recorder, afterInsertion))
            .ReconcileAsync(scenario.Attempt.StoreId, scenario.Attempt.FlowId!));
        var reserved = await scenario.Current(); var proof = JsonSerializer.Deserialize<SolanaReceiptProof>(reserved.ReceiptProof!)!;
        Assert.Equal("25025000", proof.Gross); Assert.Equal(separateFee ? "25000" : "0", proof.AdditionalFee);
        Assert.Equal("25025000", reserved.VerifiedAmountAtomic);
        Assert.True(proof.Matches(reserved, scenario.Evidence()));
        await scenario.Service(scenario.Verifier()).ReconcileOutstandingAsync();
        Assert.Equal(FlowAttemptState.Settled, (await scenario.Current()).State);
        await using var host = database.Stores.CreateContext();
        var payment = Assert.Single(await host.Payments.Where(p => p.InvoiceDataId == scenario.Attempt.InvoiceId).ToArrayAsync());
        Assert.Equal(separateFee ? 25m : 25.025m, payment.Amount);
        Assert.False((proof with { GrossAmountAtomic = "25024999" }).Matches(reserved, scenario.Evidence()));
        Assert.False((proof with { AdditionalFeeAmountAtomic = "1" }).Matches(reserved, scenario.Evidence()));
    }

    [Theory]
    [InlineData(false, false)][InlineData(false, true)][InlineData(true, false)][InlineData(true, true)]
    public async Task V1AndRoutedV0ReachRecorderOnlyForBoundRecipient(bool v1, bool wrongRecipient)
    {
        await using var scenario = await ReceiptScenario.Create(database);
        var request = SolanaReceiptRequest.Create(scenario.Attempt, scenario.Evidence());
        scenario.Transaction = v1 ? RoutedReceiptFixture.V1(request) : RoutedReceiptFixture.RoutedV0(request);
        if (wrongRecipient)
        {
            var other = ReceiptFixture.Address(8);
            if (v1) scenario.Transaction["transaction"]!["message"]!["accountKeys"]![2] = SolanaAddress.AssociatedTokenAccount(other);
            else scenario.Transaction["meta"]!["loadedAddresses"]!["writable"]![0] = SolanaAddress.AssociatedTokenAccount(other);
            foreach (var name in new[] { "preTokenBalances", "postTokenBalances" }) scenario.Transaction["meta"]![name]![1]!["owner"] = other;
        }
        await scenario.Notify(scenario.Service(scenario.Verifier()));
        if (wrongRecipient) { await scenario.AssertNoPayment(); Assert.Null((await scenario.Current()).ReceiptProof); }
        else Assert.Equal(FlowAttemptState.Settled, (await scenario.Current()).State);
    }

    [Fact]
    public async Task UnpaidCheckoutPollsWithoutFailureBackoffThenLostWebhookSettlesAfterExpiry()
    {
        await using var scenario = await ReceiptScenario.Create(database);
        scenario.SnapshotMutation = node =>
        {
            node["execution"]!["status"] = "initiated"; node["risk"]!["status"] = "unknown";
            node["settlement"] = new JsonObject { ["status"] = "none" };
        };
        var rpc = new ReceiptFixture.Rpc(scenario.Transaction);
        for (var i = 0; i < 4; i++)
        {
            await scenario.Service(ReceiptFixture.Verifier(rpc, clock: scenario.Clock)).ReconcileOutstandingAsync();
            var waiting = await scenario.Current();
            Assert.Equal(ReceiptVerificationState.Pending, waiting.VerificationState);
            Assert.Equal(ReceiptReason.AwaitingProvider, waiting.VerificationReason); Assert.Equal(0, waiting.VerificationFailures);
            Assert.Equal(scenario.Clock.GetUtcNow().AddMinutes(1), waiting.VerificationRetryAt); Assert.Null(waiting.Error);
            scenario.Clock.Advance(TimeSpan.FromMinutes(1));
        }
        Assert.Equal(0, rpc.Calls); await scenario.AssertNoPayment();
        scenario.Clock.Advance(TimeSpan.FromMinutes(20));
        scenario.SnapshotMutation = node => node["status"] = "expired"; // authoritative execution/settlement still successful
        scenario.Transaction["blockTime"] = scenario.Clock.GetUtcNow().AddSeconds(-1).ToUnixTimeSeconds();
        await scenario.Service(scenario.Verifier()).ReconcileOutstandingAsync(); // no webhook
        Assert.Equal(FlowAttemptState.Settled, (await scenario.Current()).State);
        await using var host = database.Stores.CreateContext();
        var payment = Assert.Single(await host.Payments.Where(p => p.InvoiceDataId == scenario.Attempt.InvoiceId).ToArrayAsync());
        Assert.True(payment.Created > scenario.Attempt.ExpiresAt);
    }

    [Theory]
    [InlineData("expired")][InlineData("cancelled")]
    public async Task OrdinaryTerminalCheckoutDoesNotBecomeVerificationFailure(string status)
    {
        await using var scenario = await ReceiptScenario.Create(database);
        scenario.SnapshotMutation = node =>
        {
            node["status"] = status; node["execution"]!["status"] = status;
            node["settlement"] = new JsonObject { ["status"] = "none" };
        };
        await scenario.Service(scenario.Verifier()).ReconcileOutstandingAsync();
        var current = await scenario.Current(); await scenario.AssertNoPayment();
        Assert.Equal(FlowAttemptState.Cancelled, current.State); Assert.Equal(ReceiptVerificationState.Pending, current.VerificationState);
        Assert.Equal(ReceiptReason.ProviderTerminal, current.VerificationReason); Assert.Equal(0, current.VerificationFailures); Assert.Null(current.VerificationRetryAt);
    }

    [Theory]
    [InlineData("expired", true)][InlineData("cancelled", true)][InlineData("unpaid", true)]
    [InlineData("routing", true)][InlineData("settling", true)]
    [InlineData("expired", false)][InlineData("cancelled", false)][InlineData("unpaid", false)]
    [InlineData("routing", false)][InlineData("settling", false)]
    public async Task ReportedUnreservedReceiptSurvivesContradictoryLifecycle(string lifecycle, bool alreadyHeld)
    {
        await using var scenario = await ReceiptScenario.Create(database, amount: "110100000", invoiceUsd: 100m, merchantFee: true, feeBps: 10);
        var events = new List<string>();
        using var subscription = scenario.Events.Subscribe<InvoiceEvent>(e => events.Add(e.Name));
        using var updateSubscription = scenario.Events.Subscribe<InvoiceNeedUpdateEvent>(_ => events.Add("update"));
        var firstVerifier = alreadyHeld ? scenario.Verifier() : ReceiptFixture.Verifier(new ReceiptFixture.Rpc(scenario.Transaction, "finality"));
        await scenario.Service(firstVerifier).ReconcileAsync(scenario.Attempt.StoreId, scenario.Attempt.FlowId!);
        var before = await scenario.Current();
        Assert.Null(before.SettlementTransactionId); Assert.Null(before.ReceiptProof);
        Assert.Equal(scenario.TransactionId, before.ReportedSignature); Assert.Equal("110100000", before.ReportedAmountAtomic);
        Assert.Equal(alreadyHeld ? ReceiptReason.OverpaymentReview : ReceiptReason.NotFinalized, before.VerificationReason);
        Assert.Equal(alreadyHeld ? "110100000" : null, before.VerifiedAmountAtomic);
        scenario.SnapshotMutation = node => SetLifecycleSnapshot(node, lifecycle);
        var rpc = new ReceiptFixture.Rpc(scenario.Transaction);
        var service = scenario.Service(ReceiptFixture.Verifier(rpc));
        for (var poll = 0; poll < 2; poll++)
        {
            var previous = await scenario.Current();
            scenario.Clock.Advance(previous.VerificationRetryAt!.Value - scenario.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
            await service.ReconcileOutstandingAsync();
            var current = await scenario.Current();
            Assert.Equal(FlowAttemptState.Created, current.State);
            Assert.Equal(ReceiptVerificationState.Held, current.VerificationState);
            Assert.Equal(alreadyHeld ? before.VerificationReason : ReceiptReason.ProviderEvidenceHeld, current.VerificationReason);
            Assert.Equal(before.ReportedSignature, current.ReportedSignature);
            Assert.Equal(before.ReportedAmountAtomic, current.ReportedAmountAtomic);
            Assert.Equal(before.VerifiedAmountAtomic, current.VerifiedAmountAtomic);
            Assert.Null(current.SettlementTransactionId); Assert.Null(current.ReceiptProof);
            Assert.True(current.VerificationObservedAt > previous.VerificationObservedAt);
            Assert.NotNull(current.VerificationRetryAt);
            Assert.Contains(await scenario.Repository.ListOutstandingAsync(500, eligibleAt: current.VerificationRetryAt), a => a.Id == current.Id);
        }
        await scenario.AssertNoPayment(); Assert.Empty(events); Assert.Equal(0, rpc.Calls);
    }

    [Fact]
    public async Task StaleTerminalPollCannotCancelConcurrentlyRegisteredUnreservedReceipt()
    {
        await using var scenario = await ReceiptScenario.Create(database, amount: "110100000", invoiceUsd: 100m, merchantFee: true, feeBps: 10);
        var events = new List<string>();
        using var subscription = scenario.Events.Subscribe<InvoiceEvent>(e => events.Add(e.Name));
        using var updateSubscription = scenario.Events.Subscribe<InvoiceNeedUpdateEvent>(_ => events.Add("update"));
        scenario.SnapshotMutation = node => SetLifecycleSnapshot(node, "expired");
        await using var context = database.CreateDbContext();
        var gate = new TerminalUpdateGate();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<FireblocksDbContext>()
            .UseNpgsql(context.Database.GetConnectionString()).AddInterceptors(gate).Options);
        var stalePoll = scenario.Service(scenario.Verifier(), repository: new FlowPaymentAttemptRepository(factory))
            .ReconcileAsync(scenario.Attempt.StoreId, scenario.Attempt.FlowId!);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        FlowPaymentAttempt candidate;
        try
        {
            candidate = await scenario.Current();
            Assert.True(await scenario.Repository.RegisterReceiptCandidateAsync(candidate, scenario.Evidence(), scenario.Clock.GetUtcNow()));
            var observation = await scenario.Verifier().VerifyAsync(SolanaReceiptRequest.Create(candidate, scenario.Evidence()));
            Assert.Equal(ReceiptReason.OverpaymentReview, observation.Reason);
            Assert.True(await scenario.Repository.ObserveReceiptAsync(candidate, observation, scenario.Evidence().AmountAtomic, scenario.Clock.GetUtcNow()));
            candidate.Error = "Settlement receipt requires review."; candidate.ProviderStatus = "source_confirmed"; candidate.RiskStatus = "cleared";
            await scenario.Repository.UpdateReconciliationDiagnosticAsync(candidate);
        }
        finally { gate.Release.TrySetResult(); }
        await stalePoll;
        var current = await scenario.Current();
        Assert.Equal(FlowAttemptState.Created, current.State); Assert.Equal(ReceiptReason.OverpaymentReview, current.VerificationReason);
        Assert.Equal(candidate.ReportedSignature, current.ReportedSignature); Assert.Equal(candidate.ReportedAmountAtomic, current.ReportedAmountAtomic);
        Assert.Equal(candidate.VerifiedAmountAtomic, current.VerifiedAmountAtomic); Assert.Equal(candidate.Error, current.Error);
        Assert.Equal(candidate.ProviderStatus, current.ProviderStatus); Assert.Equal(candidate.RiskStatus, current.RiskStatus);
        Assert.Null(current.SettlementTransactionId); Assert.Null(current.ReceiptProof);
        Assert.Contains(await scenario.Repository.ListOutstandingAsync(500, eligibleAt: current.VerificationRetryAt), a => a.Id == current.Id);
        await scenario.AssertNoPayment(); Assert.Empty(events);
    }

    private static void SetLifecycleSnapshot(JsonObject node, string lifecycle)
    {
        var terminal = lifecycle is "expired" or "cancelled";
        var processing = lifecycle is "routing" or "settling";
        node["status"] = terminal ? lifecycle : "pending";
        node["execution"]!["status"] = terminal ? lifecycle : processing ? "source_confirmed" : "initiated";
        node["risk"]!["status"] = "unknown";
        node["settlement"] = new JsonObject { ["status"] = processing ? lifecycle : "none",
            ["amountAtomic"] = processing ? "0" : null, ["amount"] = processing ? "0" : null };
    }

    private sealed class TerminalUpdateGate : DbCommandInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            var where = command.CommandText.IndexOf("WHERE", StringComparison.OrdinalIgnoreCase);
            if (where >= 0 && Regex.IsMatch(command.CommandText[..where], @"\bstate""?\s*=", RegexOptions.CultureInvariant))
            { Entered.TrySetResult(); await Release.Task.WaitAsync(ct); }
            return result;
        }
    }

    [Fact]
    public async Task OutageBackoffSurvivesRestartThenVerificationReleasesExactDeliveredAmountNotInvoicePrice()
    {
        await using var scenario = await ReceiptScenario.Create(database, amount: "24999999");
        var down = new ReceiptFixture.Rpc(scenario.Transaction, "outage");
        await scenario.Service(ReceiptFixture.Verifier(down)).ReconcileOutstandingAsync();
        var first = await scenario.Current(); Assert.Equal(ReceiptReason.RpcUnavailable, first.VerificationReason);
        var up = new ReceiptFixture.Rpc(scenario.Transaction);
        var recovered = scenario.Service(ReceiptFixture.Verifier(up));
        await recovered.ReconcileOutstandingAsync(); Assert.Equal(0, up.Calls); // durable backoff
        scenario.Clock.Advance(TimeSpan.FromMinutes(1));
        await recovered.ReconcileOutstandingAsync();
        await using var host = database.Stores.CreateContext();
        var payment = Assert.Single(await host.Payments.Where(p => p.InvoiceDataId == scenario.Attempt.InvoiceId).ToArrayAsync());
        Assert.Equal(24.999999m, payment.Amount);
        Assert.True((await scenario.Invoices.GetInvoice(scenario.Attempt.InvoiceId)).IsUnderPaid);
        Assert.Equal(25m, (await scenario.Current()).RequestedUsd);
        Assert.True((await scenario.Current()).VerificationRevision > first.VerificationRevision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrashesBeforeOrAfterHostInsertionRecoverPersistedProofWithoutDuplicateEvents(bool afterInsertion)
    {
        await using var scenario = await ReceiptScenario.Create(database);
        var events = new List<string>();
        using var subscription = scenario.Events.Subscribe<InvoiceEvent>(e => events.Add(e.Name));
        var crash = new CrashRecorder(scenario.Recorder, afterInsertion);
        await Assert.ThrowsAsync<IOException>(() => scenario.Service(scenario.Verifier(), crash)
            .ReconcileAsync(scenario.Attempt.StoreId, scenario.Attempt.FlowId!));
        var reserved = await scenario.Current();
        Assert.Equal(FlowAttemptState.Created, reserved.State);
        Assert.NotNull(reserved.ReceiptProof); Assert.Equal(ReceiptVerificationState.Verified, reserved.VerificationState);
        if (!afterInsertion) { await scenario.AssertNoPayment(); Assert.Empty(events); }
        await scenario.Service(scenario.Verifier()).ReconcileOutstandingAsync();
        Assert.Equal(FlowAttemptState.Settled, (await scenario.Current()).State);
        await using var host = database.Stores.CreateContext();
        Assert.Single(await host.Payments.Where(p => p.InvoiceDataId == scenario.Attempt.InvoiceId).ToArrayAsync());
        Assert.Single(events, e => e == InvoiceEvent.ReceivedPayment);
        Assert.Single(events, e => e == InvoiceEvent.PaymentSettled);
    }

    [Fact]
    public async Task OlderFeeFreeProofEnvelopeRecoversWithoutChangingEconomicEvidence()
    {
        await using var scenario = await ReceiptScenario.Create(database);
        await Assert.ThrowsAsync<IOException>(() => scenario.Service(scenario.Verifier(), new CrashRecorder(scenario.Recorder, false))
            .ReconcileAsync(scenario.Attempt.StoreId, scenario.Attempt.FlowId!));
        var reserved = await scenario.Current();
        var old = JsonNode.Parse(reserved.ReceiptProof!)!.AsObject();
        old.Remove("GrossAmountAtomic"); old.Remove("AdditionalFeeAmountAtomic");
        old["Request"]!.AsObject().Remove("InvoiceAmountAtomic"); old["Request"]!.AsObject().Remove("MerchantFeeBasisPoints");
        var serialized = old.ToJsonString();
        await using (var flow = database.CreateDbContext())
        {
            await flow.PaymentAttempts.Where(a => a.Id == reserved.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.ReceiptProof, serialized));
            await flow.ReceiptClaims.Where(c => c.AttemptId == reserved.Id).ExecuteUpdateAsync(u => u.SetProperty(c => c.Proof, serialized));
        }
        await scenario.Service(scenario.Verifier()).ReconcileOutstandingAsync();
        Assert.Equal(FlowAttemptState.Settled, (await scenario.Current()).State);
        await using var host = database.Stores.CreateContext();
        Assert.Equal(25m, Assert.Single(await host.Payments.Where(p => p.InvoiceDataId == reserved.InvoiceId).ToArrayAsync()).Amount);
    }

    [Theory]
    [InlineData("short")][InlineData("unknownExtra")]
    public async Task FeeEnabledUnprovenReceiptsCannotReachReservationOrRecorder(string fault)
    {
        await using var scenario = await ReceiptScenario.Create(database, merchantFee: true, inner: true, feeBps: 10);
        if (fault == "short") scenario.Transaction["meta"]!["postTokenBalances"]![1]!["uiTokenAmount"]!["amount"] = "24999999";
        else RoutedReceiptFixture.AddFee(scenario.Transaction, 25001);
        await scenario.Service(scenario.Verifier()).ReconcileAsync(scenario.Attempt.StoreId, scenario.Attempt.FlowId!);
        var current = await scenario.Current();
        Assert.Equal(ReceiptVerificationState.Held, current.VerificationState);
        Assert.Null(current.SettlementTransactionId); Assert.Null(current.ReceiptProof); await scenario.AssertNoPayment();
    }

    [Fact]
    public async Task ChangedEvidenceAfterReservationAndStateChangedDuringRpcCannotCredit()
    {
        await using var scenario = await ReceiptScenario.Create(database);
        await Assert.ThrowsAsync<IOException>(() => scenario.Service(scenario.Verifier(), new CrashRecorder(scenario.Recorder, false))
            .ReconcileAsync(scenario.Attempt.StoreId, scenario.Attempt.FlowId!));
        scenario.TransactionId = ReceiptFixture.Signature(8);
        scenario.Transaction["transaction"]!["signatures"]![0] = scenario.TransactionId;
        await scenario.Service(scenario.Verifier()).ReconcileAsync(scenario.Attempt.StoreId, scenario.Attempt.FlowId!);
        await scenario.AssertNoPayment();
        Assert.Equal(ReceiptReason.SignatureConflict, (await scenario.Current()).VerificationReason);

        await using var changed = await ReceiptScenario.Create(database);
        var verifier = new AfterVerifier(changed.Verifier(), async () =>
        {
            await using var flow = database.CreateDbContext();
            await flow.PaymentAttempts.Where(a => a.Id == changed.Attempt.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.State, FlowAttemptState.ManualReconciliationRequired));
        });
        await changed.Service(verifier).ReconcileAsync(changed.Attempt.StoreId, changed.Attempt.FlowId!);
        await changed.AssertNoPayment();
        Assert.Null((await changed.Current()).SettlementTransactionId);
    }

    [Fact]
    public async Task RecorderBoundaryRejectsNoProofUnpersistedProofAndChangedPersistedBinding()
    {
        await using var scenario = await ReceiptScenario.Create(database);
        var evidence = scenario.Evidence() with { ReceivedAt = ReceiptFixture.Now };
        var proof = (await scenario.Verifier().VerifyAsync(SolanaReceiptRequest.Create(scenario.Attempt, evidence))).Proof!;
        var candidate = await scenario.Current(); ReserveFields(candidate, evidence);
        Assert.False(await scenario.Repository.ReserveSettlementAsync(candidate, null));
        Assert.Equal(FlowPaymentRecordResult.Conflict, await scenario.Recorder.RecordAsync(scenario.Attempt, evidence, null));
        Assert.Equal(FlowPaymentRecordResult.Conflict, await scenario.Recorder.RecordAsync(scenario.Attempt, evidence, proof));
        await scenario.AssertNoPayment();
        await Assert.ThrowsAsync<IOException>(() => scenario.Service(scenario.Verifier(), new CrashRecorder(scenario.Recorder, false))
            .ReconcileAsync(scenario.Attempt.StoreId, scenario.Attempt.FlowId!));
        var reserved = await scenario.Current();
        await using (var flow = database.CreateDbContext())
            await flow.PaymentAttempts.Where(a => a.Id == reserved.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.EnvironmentId, "changed-environment"));
        Assert.Equal(FlowPaymentRecordResult.Conflict, await scenario.Recorder.RecordAsync(reserved, evidence, proof));
        await scenario.AssertNoPayment();
    }

    [Theory]
    [InlineData("24.999999")]
    [InlineData("250")]
    public async Task GenuineAtomicProofCannotAuthorizeDifferentDecimalCredit(string decimalAmount)
    {
        await using var scenario = await ReceiptScenario.Create(database);
        var events = new List<string>(); using var subscription = scenario.Events.Subscribe<InvoiceEvent>(e => events.Add(e.Name));
        var evidence = scenario.Evidence();
        var proof = (await scenario.Verifier().VerifyAsync(SolanaReceiptRequest.Create(scenario.Attempt, evidence))).Proof!;
        var altered = evidence with { TokenAmount = decimal.Parse(decimalAmount, CultureInfo.InvariantCulture), Amount = decimalAmount, ReceivedAt = ReceiptFixture.Now };
        var candidate = await scenario.Current(); ReserveFields(candidate, altered);
        Assert.False(await scenario.Repository.ReserveSettlementAsync(candidate, proof));
        Assert.Equal(FlowPaymentRecordResult.Conflict, await scenario.Recorder.RecordAsync(candidate, altered, proof));
        await scenario.AssertNoPayment(); Assert.Empty(events); Assert.Null((await scenario.Current()).ReceiptProof);
    }

    [Fact]
    public async Task DirectRecorderCannotBackdatePaymentBeforeProvedDelivery()
    {
        await using var scenario = await ReceiptScenario.Create(database);
        await Assert.ThrowsAsync<IOException>(() => scenario.Service(scenario.Verifier(), new CrashRecorder(scenario.Recorder, false))
            .ReconcileAsync(scenario.Attempt.StoreId, scenario.Attempt.FlowId!));
        var current = await scenario.Current();
        var evidence = scenario.Evidence(); var proof = JsonSerializer.Deserialize<SolanaReceiptProof>(current.ReceiptProof!)!;
        Assert.Equal(FlowPaymentRecordResult.Conflict, await scenario.Recorder.RecordAsync(current,
            evidence with { ReceivedAt = proof.BlockTime.AddSeconds(-1) }, proof));
        await scenario.AssertNoPayment();
    }

    [Fact]
    public async Task SignatureLeaseSerializesCandidateRegistrationWithHostInsertion()
    {
        var signature = ReceiptFixture.Signature(49);
        await using var first = await ReceiptScenario.Create(database, signature: signature);
        await using var other = await ReceiptScenario.Create(database, signature: signature);
        var barrier = new AuthorizationBarrier(first.Repository);
        var guardedRecorder = first.CreateRecorder(barrier);
        var recording = first.Service(first.Verifier(), guardedRecorder).ReconcileAsync(first.Attempt.StoreId, first.Attempt.FlowId!);
        await barrier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await first.AssertNoPayment();
        var competitor = await other.Current();
        var registration = other.Repository.RegisterReceiptCandidateAsync(competitor, other.Evidence(), ReceiptFixture.Now);
        try
        {
            await using var context = database.CreateDbContext();
            await context.Database.OpenConnectionAsync();
            await using var command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT pg_try_advisory_lock(hashtextextended(@key, 0))";
            var parameter = command.CreateParameter(); parameter.ParameterName = "key";
            parameter.Value = FlowPaymentAttemptRepository.ReceiptLockKey(signature); command.Parameters.Add(parameter);
            Assert.False((bool)(await command.ExecuteScalarAsync())!);
            Assert.False(registration.IsCompleted);
            Assert.Null((await other.Current()).ReportedSignature);
        }
        finally { barrier.Release.TrySetResult(); }
        await recording;
        Assert.True(await registration);
        await other.Service(other.Verifier()).ReconcileAsync(other.Attempt.StoreId, other.Attempt.FlowId!);
        Assert.Equal(FlowAttemptState.Settled, (await first.Current()).State);
        Assert.Equal(ReceiptReason.SignatureConflict, (await other.Current()).VerificationReason);
        await other.AssertNoPayment();
    }

    [Fact]
    public async Task EligibilityIsFilteredBeforeTheFiveHundredRowPollingLimit()
    {
        var store = Guid.NewGuid().ToString("N");
        await using var context = database.CreateDbContext();
        for (var i = 0; i <= 500; i++)
            context.PaymentAttempts.Add(new FlowPaymentAttempt { Id = store + i, StoreId = store, InvoiceId = store + i,
                AttemptNumber = 1, FlowId = store + i, State = FlowAttemptState.Created, ApiEndpoint = "https://provider.test", EnvironmentId = "env",
                RequestedUsd = 25m, CreationRequest = "{}", CreatedAt = ReceiptFixture.Now.AddDays(-1).AddSeconds(i),
                ExpiresAt = ReceiptFixture.Now, VerificationRetryAt = i < 500 ? ReceiptFixture.Now.AddMinutes(15) : null });
        await context.SaveChangesAsync();
        var eligible = await new FlowPaymentAttemptRepository(database).ListOutstandingAsync(500, eligibleAt: ReceiptFixture.Now);
        Assert.Equal(store + "500", Assert.Single(eligible).Id);
        await context.PaymentAttempts.Where(a => a.StoreId == store).ExecuteDeleteAsync();
    }

    [Fact]
    public async Task ReportedDecimalZeroWithoutAtomicMetadataIsKnownZeroNotUnknown()
    {
        await using var scenario = await ReceiptScenario.Create(database, amount: "0"); scenario.OmitAtomic = true;
        await scenario.Service(scenario.Verifier()).ReconcileAsync(scenario.Attempt.StoreId, scenario.Attempt.FlowId!);
        var current = await scenario.Current(); Assert.Equal("0", current.ReportedAmountAtomic);
        Assert.Null(current.VerifiedAmountAtomic); await scenario.AssertNoPayment();
    }

    [Fact]
    public async Task GlobalPostgresClaimUniquenessAndKnownCompetingClaimsHoldAcrossStores()
    {
        var signature = ReceiptFixture.Signature(33);
        await using var first = await ReceiptScenario.Create(database, signature: signature);
        await using var second = await ReceiptScenario.Create(database, signature: signature);
        var a = await first.Current(); var b = await second.Current();
        ReserveFields(a, first.Evidence()); ReserveFields(b, second.Evidence());
        var proofA = (await first.Verifier().VerifyAsync(SolanaReceiptRequest.Create(a, first.Evidence()))).Proof!;
        var proofB = (await second.Verifier().VerifyAsync(SolanaReceiptRequest.Create(b, second.Evidence()))).Proof!;
        var results = await Task.WhenAll(first.Repository.ReserveSettlementAsync(a, proofA), second.Repository.ReserveSettlementAsync(b, proofB));
        Assert.Single(results, r => r);
        var winner = results[0] ? first : second; var loser = results[0] ? second : first;
        await loser.Service(loser.Verifier()).ReconcileAsync(loser.Attempt.StoreId, loser.Attempt.FlowId!);
        await loser.AssertNoPayment();
        Assert.Equal(ReceiptReason.SignatureConflict, (await loser.Current()).VerificationReason);
        // Once a competing claim is known, even the reserved original remains held.
        await winner.Service(winner.Verifier()).ReconcileAsync(winner.Attempt.StoreId, winner.Attempt.FlowId!);
        await winner.AssertNoPayment();
        await using var flow = database.CreateDbContext();
        Assert.Single(await flow.ReceiptClaims.AsNoTracking().Where(c => c.Signature == signature).ToArrayAsync());
        var duplicate = new FlowReceiptClaim { Network = SolanaReceiptProof.Mainnet, Signature = signature, AttemptId = loser.Attempt.Id };
        flow.ReceiptClaims.Add(duplicate);
        await Assert.ThrowsAsync<DbUpdateException>(() => flow.SaveChangesAsync());
    }

    [Fact]
    public async Task HistoricalClaimsAreNotReissuedRewrittenOrMarkedVerified()
    {
        await using var historical = await ReceiptScenario.Create(database, signature: ReceiptFixture.Signature(34));
        var evidence = historical.Evidence();
        // Synthetic pre-upgrade host payment with no receipt-proof field.
        var data = BtcPayFlowPaymentRecorder.CreatePaymentData(
            await historical.Invoices.GetInvoice(historical.Attempt.InvoiceId), historical.Attempt, evidence,
            historical.Handler, FakeReceiptVerifier.Proof(historical.Attempt, evidence));
        var legacyBlob = new PaymentBlob { Destination = evidence.Destination, Divisibility = 6 }.SetDetails(historical.Handler,
            new FireblocksPaymentDetails { AttemptId = historical.Attempt.Id, FlowId = historical.Attempt.FlowId!, TransactionId = evidence.TransactionId,
                Asset = "USDC", Network = "SOL", ChainId = "101", TokenAddress = FireblocksStoreConfig.UsdcMint, TokenDecimals = 6,
                Amount = evidence.Amount, AmountAtomic = evidence.AmountAtomic, Destination = evidence.Destination, RequestedUsd = 25m });
        data.SetBlob(historical.Handler.PaymentMethodId, legacyBlob);
        await using (var host = database.Stores.CreateContext()) { host.Payments.Add(data); await host.SaveChangesAsync(); }
        await using (var flow = database.CreateDbContext())
        {
            await flow.PaymentAttempts.Where(a => a.Id == historical.Attempt.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.State, FlowAttemptState.Settled)
                .SetProperty(a => a.SettlementTransactionId, evidence.TransactionId));
        }
        await historical.Service(historical.Verifier()).ReconcileOutstandingAsync();
        Assert.Null((await historical.Current()).VerificationObservedAt);
        await using var competing = await ReceiptScenario.Create(database, signature: evidence.TransactionId);
        await competing.Service(competing.Verifier()).ReconcileAsync(competing.Attempt.StoreId, competing.Attempt.FlowId!);
        await competing.AssertNoPayment();
        Assert.Equal(ReceiptReason.SignatureConflict, (await competing.Current()).VerificationReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreUpgradeReservationsNeedNewProofAndDuplicateLegacyTombstoneNeverCredits(bool conflicted)
    {
        await using var scenario = await ReceiptScenario.Create(database);
        await using (var flow = database.CreateDbContext())
        {
            await flow.PaymentAttempts.Where(a => a.Id == scenario.Attempt.Id).ExecuteUpdateAsync(u =>
                u.SetProperty(a => a.SettlementTransactionId, scenario.TransactionId)
                 .SetProperty(a => a.SettlementAmountAtomic, "25000000").SetProperty(a => a.SettlementAmount, 25m));
            flow.ReceiptClaims.Add(new FlowReceiptClaim { Network = SolanaReceiptProof.Mainnet,
                Signature = scenario.TransactionId, AttemptId = conflicted ? null : scenario.Attempt.Id });
            await flow.SaveChangesAsync();
        }
        var unavailable = ReceiptFixture.Verifier(new ReceiptFixture.Rpc(scenario.Transaction, "outage"));
        await scenario.Service(unavailable).ReconcileAsync(scenario.Attempt.StoreId, scenario.Attempt.FlowId!);
        await scenario.AssertNoPayment(); Assert.Null((await scenario.Current()).ReceiptProof);
        await scenario.Service(scenario.Verifier()).ReconcileAsync(scenario.Attempt.StoreId, scenario.Attempt.FlowId!);
        var current = await scenario.Current();
        if (conflicted)
        {
            await scenario.AssertNoPayment(); Assert.Equal(ReceiptReason.SignatureConflict, current.VerificationReason);
            await using var flow = database.CreateDbContext();
            await flow.ReceiptClaims.Where(c => c.Signature == scenario.TransactionId).ExecuteDeleteAsync();
        }
        else Assert.Equal(FlowAttemptState.Settled, current.State);
    }

    [Fact]
    public async Task SafeStoreProjectionExcludesOtherTenantsProviderPayloadsAndUnknownZeroAmounts()
    {
        await using var own = await ReceiptScenario.Create(database);
        await using var other = await ReceiptScenario.Create(database);
        var verifier = ReceiptFixture.Verifier(new ReceiptFixture.Rpc(own.Transaction, "outage"));
        await own.Service(verifier).ReconcileAsync(own.Attempt.StoreId, own.Attempt.FlowId!);
        var context = new DefaultHttpContext(); context.SetStoreData(new StoreData { Id = own.Attempt.StoreId });
        var controller = new UIFireblocksController(null!, own.Handler, new ConfigurationBuilder().Build(), attempts: own.Repository)
        { ControllerContext = new ControllerContext { HttpContext = context } };
        var result = Assert.IsType<JsonResult>(await controller.Receipts(own.Attempt.InvoiceId));
        var entry = Assert.Single(Assert.IsAssignableFrom<IEnumerable<FlowReceiptVerificationResult>>(result.Value));
        Assert.Equal(own.Attempt.Id, entry.AttemptId); Assert.Equal("pending", entry.State);
        Assert.Equal("RpcUnavailable", entry.Reason); Assert.Null(entry.VerifiedAmountAtomic);
        var foreign = Assert.IsType<JsonResult>(await controller.Receipts(other.Attempt.InvoiceId));
        Assert.Empty(Assert.IsAssignableFrom<IEnumerable<FlowReceiptVerificationResult>>(foreign.Value));
        var safe = JsonSerializer.Serialize(result.Value);
        Assert.DoesNotContain("https", safe); Assert.DoesNotContain(TestData.Credential, safe); Assert.DoesNotContain("CreationRequest", safe);
        Assert.Contains(typeof(UIFireblocksController).GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>(), a => a.Policy is not null);
    }

    [Fact]
    public async Task MigrationImportsLegacyReservationsAndTombstonesDuplicatesWithoutVerifyingHistory()
    {
        // Separate disposable database: this test intentionally exercises the actual
        // upgrade SQL from the old plugin schema, not EnsureCreated's current model.
        using var legacy = new ResetDatabase();
        await using var context = legacy.CreateDbContext();
        await context.Database.ExecuteSqlRawAsync("DROP SCHEMA \"Fireblocks\" CASCADE");
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261101000000_AddFlowSettlement");
        var creation = "{}";
        foreach (var (id, signature) in new[] { ("a", "unique"), ("b", "duplicate"), ("c", "duplicate") })
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "Fireblocks".fireblocks_payment_attempts
                (id, store_id, invoice_id, attempt_number, created_at, expires_at, api_endpoint, environment_id, requested_usd, creation_request, state, settlement_transaction_id)
                VALUES ({id}, {id}, {id}, 1, {ReceiptFixture.Now}, {ReceiptFixture.Now}, 'https://provider.test', 'env', 25, {creation}, 4, {signature})
                """);
        await migrator.MigrateAsync();
        var claims = await context.ReceiptClaims.AsNoTracking().ToArrayAsync();
        Assert.Equal("a", Assert.Single(claims, c => c.Signature == "unique").AttemptId);
        Assert.Null(Assert.Single(claims, c => c.Signature == "duplicate").AttemptId);
        Assert.All(claims, c => Assert.Null(c.Proof));
        Assert.All(await context.PaymentAttempts.AsNoTracking().ToArrayAsync(), a =>
        { Assert.Equal(FlowAttemptState.Settled, a.State); Assert.Null(a.VerificationObservedAt); Assert.Null(a.ReceiptProof); });
        Assert.All(await context.PaymentAttempts.AsNoTracking().ToArrayAsync(), a => Assert.True(a.ReceiptNotificationBaselined));
        Assert.Empty(await context.ReceiptNotifications.ToArrayAsync());
        Assert.False(context.Database.HasPendingModelChanges());
    }

    private static void ReserveFields(FlowPaymentAttempt attempt, FlowSettlementEvidence evidence)
    { attempt.SettlementTransactionId = evidence.TransactionId; attempt.SettlementAmountAtomic = evidence.AmountAtomic;
      attempt.SettlementAmount = evidence.TokenAmount; attempt.SettlementCompletedAt = evidence.CompletedAt; }
    private sealed class AuthorizationBarrier(IFlowPaymentAttemptRepository inner) : IFlowPaymentAttemptRepository
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<bool> HasReceiptAuthorizationAsync(FlowPaymentAttempt a, FlowSettlementEvidence e, SolanaReceiptProof p, CancellationToken ct = default)
        {
            var authorized = await inner.HasReceiptAuthorizationAsync(a, e, p, ct);
            if (authorized) { Entered.TrySetResult(); await Release.Task.WaitAsync(ct); }
            return authorized;
        }
        public Task<IAsyncDisposable> LockReceiptAsync(FlowPaymentAttempt a, string s, CancellationToken ct = default) => inner.LockReceiptAsync(a, s, ct);
        public Task<FlowPaymentAttempt?> GetLatestAsync(string s, string i, CancellationToken ct = default) => inner.GetLatestAsync(s, i, ct);
        public Task<FlowPaymentAttempt?> GetByFlowIdAsync(string s, string f, CancellationToken ct = default) => inner.GetByFlowIdAsync(s, f, ct);
        public Task<IReadOnlyList<FlowPaymentAttempt>> ListAsync(string s, string i, CancellationToken ct = default) => inner.ListAsync(s, i, ct);
        public Task<IReadOnlyList<FlowPaymentAttempt>> ListOutstandingAsync(int l, CancellationToken ct = default, DateTimeOffset? at = null) => inner.ListOutstandingAsync(l, ct, at);
        public Task<IReadOnlyList<string>> ListSettledInvoiceIdsAsync(CancellationToken ct = default) => inner.ListSettledInvoiceIdsAsync(ct);
        public Task AddAsync(FlowPaymentAttempt a, CancellationToken ct = default) => inner.AddAsync(a, ct);
        public Task UpdateAsync(FlowPaymentAttempt a, CancellationToken ct = default) => inner.UpdateAsync(a, ct);
        public Task UpdateReconciliationDiagnosticAsync(FlowPaymentAttempt a, CancellationToken ct = default) => inner.UpdateReconciliationDiagnosticAsync(a, ct);
        public Task UpdateReconciliationTerminalAsync(FlowPaymentAttempt a, CancellationToken ct = default) => inner.UpdateReconciliationTerminalAsync(a, ct);
        public Task<bool> RegisterReceiptCandidateAsync(FlowPaymentAttempt a, FlowSettlementEvidence e, DateTimeOffset at, CancellationToken ct = default) => inner.RegisterReceiptCandidateAsync(a, e, at, ct);
        public Task<bool> ObserveReceiptAsync(FlowPaymentAttempt a, SolanaReceiptObservation o, string? r, DateTimeOffset at, CancellationToken ct = default) => inner.ObserveReceiptAsync(a, o, r, at, ct);
        public Task<bool> ReserveSettlementAsync(FlowPaymentAttempt a, SolanaReceiptProof? p, CancellationToken ct = default) => inner.ReserveSettlementAsync(a, p, ct);
        public Task FinalizeSettlementAsync(FlowPaymentAttempt a, CancellationToken ct = default) => inner.FinalizeSettlementAsync(a, ct);
        public Task<bool> AddWebhookEventAsync(FlowWebhookEvent e, CancellationToken ct = default) => inner.AddWebhookEventAsync(e, ct);
    }

    private sealed class CrashRecorder(IFlowPaymentRecorder inner, bool after) : IFlowPaymentRecorder
    {
        public async Task<FlowPaymentRecordResult> RecordAsync(FlowPaymentAttempt attempt, FlowSettlementEvidence evidence, SolanaReceiptProof? proof, CancellationToken ct = default)
        { if (after) await inner.RecordAsync(attempt, evidence, proof, ct); throw new IOException("synthetic crash"); }
    }
    private sealed class AfterVerifier(ISolanaReceiptVerifier inner, Func<Task> after) : ISolanaReceiptVerifier
    {
        public ReceiptReason? ConfigurationError => inner.ConfigurationError;
        public async Task<SolanaReceiptObservation> VerifyAsync(SolanaReceiptRequest request, CancellationToken ct = default)
        { var result = await inner.VerifyAsync(request, ct); await after(); return result; }
    }

    internal sealed class ReceiptScenario(ResetDatabase database) : IAsyncDisposable
    {
        public FlowPaymentAttempt Attempt { get; private set; } = null!;
        public FireblocksStoreConfig Config { get; } = TestData.Config();
        public FireblocksPaymentMethodHandler Handler { get; } = new(null!);
        public FlowPaymentAttemptRepository Repository { get; } = new(database);
        public FakeTimeProvider Clock { get; } = new(ReceiptFixture.Now);
        public EventAggregator Events { get; } = new(new BTCPayServer.Logging.Logs());
        public InvoiceRepository Invoices { get; private set; } = null!;
        public BtcPayFlowPaymentRecorder Recorder { get; private set; } = null!;
        public JsonObject Transaction { get; set; } = null!;
        public Action<JsonObject>? SnapshotMutation { get; set; }
        public string TransactionId { get; set; } = "";
        public bool OmitAtomic { get; set; }
        private string amount = "";
        public static async Task<ReceiptScenario> Create(ResetDatabase database, string amount = "25000000", byte owner = 3, bool inner = false, string? signature = null, bool merchantFee = false, decimal invoiceUsd = 25m, int feeBps = 20)
        {
            var s = new ReceiptScenario(database) { amount = amount, TransactionId = signature ?? EncodedUniqueSignature() };
            s.Config.SolanaDestinationAddress = ReceiptFixture.Address(owner);
            s.Config.MerchantFeeEnabled = merchantFee; s.Config.MerchantFeeBasisPoints = feeBps;
            var id = Guid.NewGuid().ToString("N");
            s.Attempt = new FlowPaymentAttempt { Id = "a-" + id, StoreId = "s-" + id, InvoiceId = "i-" + id, AttemptNumber = 1,
                FlowId = "f-" + id, ApiEndpoint = s.Config.ApiEndpoint, EnvironmentId = s.Config.EnvironmentId,
                RequestedUsd = invoiceUsd, CreatedAt = ReceiptFixture.Now.AddMinutes(-5), ExpiresAt = ReceiptFixture.Now.AddMinutes(10),
                State = FlowAttemptState.Created, CreationRequest = "" };
            var request = FlowPaymentRequestFactory.Create(s.Config, s.Attempt.InvoiceId, s.Attempt.Id, invoiceUsd, 900);
            s.Attempt.CreationRequest = JsonSerializer.Serialize(request);
            var store = new StoreData { Id = s.Attempt.StoreId, StoreName = "synthetic", StoreWebsite = "", StoreBlob = "{}", DerivationStrategies = "{}" };
            store.SetPaymentMethodConfig(s.Handler.PaymentMethodId, s.Config.ToStorageToken(s.Handler.Serializer));
            var invoice = new InvoiceEntity { Id = s.Attempt.InvoiceId, StoreId = s.Attempt.StoreId,
                Version = InvoiceEntity.Lastest_Version, InvoiceTime = s.Attempt.CreatedAt, ExpirationTime = s.Attempt.ExpiresAt,
                MonitoringExpiration = ReceiptFixture.Now.AddHours(1), Currency = "USD", Price = invoiceUsd };
            invoice.AddRate(new CurrencyPair("USDC", "USD"), 1m);
            invoice.SetPaymentPrompt(s.Handler.PaymentMethodId, new PaymentPrompt { ParentEntity = invoice, PaymentMethodId = s.Handler.PaymentMethodId,
                Currency = "USD", Divisibility = 2, Destination = "https://pay.dynamic.test/synthetic", Details = Newtonsoft.Json.Linq.JToken.FromObject(
                    new FireblocksPaymentPromptDetails { AttemptId = s.Attempt.Id, FlowId = s.Attempt.FlowId, PaymentUrl = "https://pay.dynamic.test/synthetic",
                        RequestedUsd = invoiceUsd, ExpiresAt = s.Attempt.ExpiresAt.ToUnixTimeSeconds() }) });
            var row = new InvoiceData { Id = invoice.Id, StoreDataId = store.Id, Status = "New" }; row.SetBlob(invoice);
            await using (var host = database.Stores.CreateContext()) { host.Stores.Add(store); host.Invoices.Add(row); await host.SaveChangesAsync(); }
            await s.Repository.AddAsync(s.Attempt);
            s.Invoices = new InvoiceRepository(database.Stores, s.Events);
            var payments = new PaymentService(s.Events, database.Stores, new PaymentMethodHandlerDictionary([s.Handler]), s.Invoices);
            s.Recorder = new BtcPayFlowPaymentRecorder(s.Invoices, payments, s.Handler, s.Events, s.Repository);
            s.Transaction = ReceiptFixture.Transaction(SolanaReceiptRequest.Create(s.Attempt, s.Evidence()), versioned: inner, inner: inner);
            return s;
        }
        private static string EncodedUniqueSignature() => NBitcoin.DataEncoders.Encoders.Base58.EncodeData(System.Security.Cryptography.SHA512.HashData(Guid.NewGuid().ToByteArray()));
        public FlowSettlementEvidence Evidence() => new(TransactionId,
            (decimal.Parse(amount, CultureInfo.InvariantCulture) / 1_000_000m).ToString(CultureInfo.InvariantCulture), amount,
            decimal.Parse(amount, CultureInfo.InvariantCulture) / 1_000_000m, ReceiptFixture.Now.AddMinutes(-2), Config.SolanaDestinationAddress, ReceiptFixture.Now.AddMinutes(-2));
        private FlowSnapshot Snapshot()
        {
            var request = JsonSerializer.Deserialize<FlowPaymentLinkRequest>(Attempt.CreationRequest)!;
            var evidence = Evidence();
            var snapshot = new FlowSnapshot { Id = Attempt.FlowId, EnvironmentId = Attempt.EnvironmentId, Mode = "payment", Status = "pending",
                Memo = request.Memo, SettlementConfig = request.SettlementConfig, DestinationConfig = request.DestinationConfig,
                Execution = new() { Status = "source_confirmed" }, Risk = new() { Status = "cleared" },
                Settlement = new() { Status = "completed", Amount = evidence.Amount, AmountAtomic = OmitAtomic ? null : amount, TransactionId = TransactionId,
                    Destination = Config.SolanaDestinationAddress, ChainName = "SOL", ChainId = "101", TokenAddress = FireblocksStoreConfig.UsdcMint,
                    Symbol = "USDC", TokenDecimals = 6, CompletedAt = evidence.CompletedAt } };
            if (SnapshotMutation is null) return snapshot;
            var node = JsonSerializer.SerializeToNode(snapshot)!.AsObject(); SnapshotMutation(node);
            return node.Deserialize<FlowSnapshot>()!;
        }
        public BtcPayFlowPaymentRecorder CreateRecorder(IFlowPaymentAttemptRepository repository) => new(Invoices,
            new PaymentService(Events, database.Stores, new PaymentMethodHandlerDictionary([Handler]), Invoices), Handler, Events, repository);
        public ISolanaReceiptVerifier Verifier() => ReceiptFixture.Verifier(new ReceiptFixture.Rpc(Transaction), clock: Clock);
        public FlowReconciliationService Service(ISolanaReceiptVerifier verifier, IFlowPaymentRecorder? recorder = null, IFlowPaymentAttemptRepository? repository = null) =>
            new(repository ?? Repository, new Configurations(Config), new FakeFlowApiClient { FlowHandler = _ => Task.FromResult(Snapshot()) }, recorder ?? Recorder,
                Clock, NullLogger<FlowReconciliationService>.Instance, new FireblocksStoreGuard(database.Stores, database, new HttpContextAccessor()), verifier);
        public async Task Notify(IFlowReconciliationService reconciliation)
        {
            var webhook = new FlowWebhookService(new Configurations(Config), Repository, reconciliation, Clock, NullLogger<FlowWebhookService>.Instance);
            var body = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { eventId = Guid.NewGuid().ToString("N"),
                eventName = "flow.settlement.updated", environmentId = Config.EnvironmentId, data = new { flowId = Attempt.FlowId } }));
            var signature = "sha256=" + Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Config.WebhookSecret), body));
            await webhook.ProcessAsync(Attempt.StoreId, body, signature);
        }
        public async Task<FlowPaymentAttempt> Current() => (await Repository.GetByFlowIdAsync(Attempt.StoreId, Attempt.FlowId!))!;
        public async Task AssertNoPayment()
        { await using var host = database.Stores.CreateContext(); Assert.False(await host.Payments.AnyAsync(p => p.InvoiceDataId == Attempt.InvoiceId)); }
        public async ValueTask DisposeAsync()
        {
            await using var flow = database.CreateDbContext();
            await flow.ReceiptClaims.Where(c => c.AttemptId == Attempt.Id).ExecuteDeleteAsync();
            await flow.PaymentAttempts.Where(a => a.Id == Attempt.Id).ExecuteDeleteAsync();
            await flow.WebhookEvents.Where(e => e.StoreId == Attempt.StoreId).ExecuteDeleteAsync();
            await using var host = database.Stores.CreateContext(); await host.Stores.Where(s => s.Id == Attempt.StoreId).ExecuteDeleteAsync();
        }
        private sealed class Configurations(FireblocksStoreConfig config) : IFlowStoreConfigurationProvider
        { public Task<FireblocksStoreConfig?> GetAsync(string storeId, CancellationToken ct = default) => Task.FromResult<FireblocksStoreConfig?>(config); }
    }
}
