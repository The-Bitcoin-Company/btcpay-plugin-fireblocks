using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using BTCPayServer.Plugins.Fireblocks.Payments;
using BTCPayServer.Rating;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public class FlowReconciliationServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ExecutionAndRiskReviewNeverSettleUntilAuthoritativeStateAllowsIt()
    {
        var factory = TestDbContextFactory.Create();
        var attempt = await SeedAttempt(factory);
        var snapshot = Snapshot(attempt, settlementStatus: "processing", risk: "cleared");
        var client = new FakeFlowApiClient { FlowHandler = _ => Task.FromResult(snapshot) };
        var recorder = new FakePaymentRecorder();
        var service = Service(factory, client, recorder);

        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);
        Assert.Empty(recorder.Payments);

        snapshot = Snapshot(attempt, settlementStatus: "completed", risk: "review");
        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);
        Assert.Empty(recorder.Payments);

        snapshot = Snapshot(attempt, settlementStatus: "completed", risk: "cleared");
        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);
        var payment = Assert.Single(recorder.Payments);
        Assert.Equal("25.000000", payment.Evidence.Amount);
        Assert.Equal("25000000", payment.Evidence.AmountAtomic);

        // A repeated notification and a new service after restart cannot add it twice.
        var restarted = Service(factory, client, recorder);
        await restarted.ReconcileAsync(attempt.StoreId, attempt.FlowId!);
        Assert.Single(recorder.Payments);
        Assert.Equal(3, client.FlowRequests.Count);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, "chain")]
    [InlineData(true, "mint")]
    [InlineData(true, "destination")]
    [InlineData(true, "config")]
    [InlineData(true, "memo")]
    [InlineData(true, "amount")]
    public async Task BothProfilesPollWithOriginalBindings(bool testnet, string? wrong)
    {
        var factory = TestDbContextFactory.Create();
        using var connection = factory.OwnedConnection;
        var attempt = await SeedAttempt(factory, testnet: testnet);
        var recorder = new FakePaymentRecorder();
        var snapshot = Snapshot(attempt, wrongField: wrong, amount: wrong == "amount" ? "24.000000" : "25.000000",
            atomic: wrong == "amount" ? "24000000" : "25000000");
        var service = Service(factory, Client(snapshot), recorder);
        await service.ReconcileOutstandingAsync();
        if (wrong is null) Assert.Single(recorder.Payments);
        else Assert.Empty(recorder.Payments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignedWebhookAndMissedEventRecoveryUseOriginalProfile(bool testnet)
    {
        var factory = TestDbContextFactory.Create();
        using var connection = factory.OwnedConnection;
        var attempt = await SeedAttempt(factory, testnet: testnet);
        var config = TestData.Config();
        config.UseBaseSepoliaTestnet = testnet;
        var recorder = new FakePaymentRecorder();
        var reconciliation = Service(factory, Client(Snapshot(attempt)), recorder);
        var webhook = new FlowWebhookService(new FakeConfigurations(config), new FlowPaymentAttemptRepository(factory),
            reconciliation, new FakeTimeProvider(Now), NullLogger<FlowWebhookService>.Instance);
        var body = System.Text.Encoding.UTF8.GetBytes("{\"eventId\":\"event-1\",\"eventName\":\"flow.settlement.updated\",\"environmentId\":\"env_test\",\"data\":{\"flowId\":\"flow-1\"}}");
        var signature = "sha256=" + Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(config.WebhookSecret), body));
        await webhook.ProcessAsync("store", body, signature);
        Assert.Single(recorder.Payments);
        await reconciliation.ReconcileOutstandingAsync();
        Assert.Single(recorder.Payments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DocumentedServerReadReachesAccountingWithExactAtomicAmount(bool testnet)
    {
        var factory = TestDbContextFactory.Create();
        var attempt = await SeedAttempt(factory, testnet: testnet);
        var json = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(
            System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "Dynamic", "flow-read.json")))!;
        json["id"] = attempt.FlowId;
        json["memo"]!["invoiceId"] = attempt.InvoiceId;
        json["memo"]!["paymentAttemptId"] = attempt.Id;
        var request = System.Text.Json.JsonSerializer.Deserialize<FlowPaymentLinkRequest>(attempt.CreationRequest)!;
        var profile = request.SettlementConfig.Settlements[0];
        json["settlementConfig"] = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(request.SettlementConfig));
        json["destinationConfig"] = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(request.DestinationConfig));
        json["settlement"]!["toAddress"] = request.DestinationConfig.Destinations[0].Identifier;
        json["toChainName"] = profile.ChainName;
        json["settlement"]!["toChainId"] = profile.ChainId;
        json["settlement"]!["toToken"] = testnet ? profile.TokenAddress.ToLowerInvariant() : profile.TokenAddress;
        if (testnet)
        {
            json["settlement"]!["toAddress"] = request.DestinationConfig.Destinations[0].Identifier.ToLowerInvariant();
            json["destinationConfig"]!["destinations"]![0]!["identifier"] = request.DestinationConfig.Destinations[0].Identifier.ToLowerInvariant();
            json["settlementConfig"]!["settlements"]![0]!["tokenAddress"] = profile.TokenAddress.ToLowerInvariant();
        }
        if (testnet) AttachUsdQuote(json, request);
        var wire = System.Text.Json.JsonSerializer.Deserialize<DynamicFlowResponse>(json.ToJsonString(),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        var recorder = new FakePaymentRecorder();
        var service = Service(factory, Client(wire.ToSnapshot(attempt.EnvironmentId)), recorder);

        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);

        var payment = Assert.Single(recorder.Payments);
        Assert.Equal(25m, payment.Evidence.TokenAmount);
        Assert.Equal("25000000", payment.Evidence.AmountAtomic);
        Assert.Equal("sanitized-settlement-signature", payment.Evidence.TransactionId);
    }

    public static IEnumerable<object[]> DeliveredFields()
    {
        foreach (var testnet in new[] { false, true })
        foreach (var field in new[] { "chain family", "chain ID", "token address", "symbol", "decimals", "recipient" })
        foreach (var kind in new[] { "absent", "null", "mismatch" })
            yield return [testnet, field, kind];
    }

    [Theory]
    [MemberData(nameof(DeliveredFields))]
    public async Task WireProfileChecksRejectContradictionsAndOnlyDeriveCanonicalMissingMetadata(bool testnet, string field, string kind)
    {
        var factory = TestDbContextFactory.Create();
        using var connection = factory.OwnedConnection;
        var attempt = await SeedAttempt(factory, testnet: testnet);
        var wire = ProfileRead(attempt, testnet);
        var (parent, name) = field switch
        {
            "chain family" => (wire.AsObject(), "toChainName"),
            "chain ID" => (wire["settlement"]!.AsObject(), "toChainId"),
            "token address" => (wire["settlement"]!.AsObject(), "toToken"),
            "symbol" => (wire["settlement"]!["toTokenInfo"]!.AsObject(), "symbol"),
            "decimals" => (wire["settlement"]!["toTokenInfo"]!.AsObject(), "decimals"),
            _ => (wire["settlement"]!.AsObject(), "toAddress")
        };
        const string untrusted = "do-not-echo/payer-link?token=untrusted-value";
        if (kind == "absent") parent.Remove(name);
        else if (kind == "null") parent[name] = null;
        else parent[name] = field == "decimals" ? JsonValue.Create(18) : JsonValue.Create(untrusted);
        var recorder = new FakePaymentRecorder();
        var service = WireService(factory, () => wire, recorder);

        await service.ReconcileOutstandingAsync();

        var persisted = (await new FlowPaymentAttemptRepository(factory).GetLatestAsync(attempt.StoreId, attempt.InvoiceId))!;
        if (testnet && (field is "symbol" or "decimals") && kind != "mismatch")
        {
            Assert.Single(recorder.Payments);
            Assert.Equal(FlowAttemptState.Settled, persisted.State);
            return;
        }
        Assert.Empty(recorder.Payments);
        Assert.Equal(FlowAttemptState.Created, persisted.State);
        Assert.Null(persisted.SettlementTransactionId);
        Assert.Null(persisted.SettlementAmount);
        Assert.Contains($"{field} ({(kind == "mismatch" ? "mismatch" : "missing")})", persisted.Error);
        Assert.DoesNotContain(untrusted, persisted.Error);
        Assert.DoesNotContain(TestData.Config().ApiCredential, persisted.Error);
        Assert.DoesNotContain(TestData.Config().WebhookSecret, persisted.Error);
        Assert.True(persisted.Error!.Length <= 512);
    }

    [Fact]
    public async Task AllMissingDeliveredFieldsFitTheStoredDiagnosticWithoutRawPayload()
    {
        var factory = TestDbContextFactory.Create();
        using var connection = factory.OwnedConnection;
        var attempt = await SeedAttempt(factory, testnet: true);
        var wire = ProfileRead(attempt, true);
        wire.AsObject().Remove("toChainName");
        wire["settlement"] = new JsonObject();
        var recorder = new FakePaymentRecorder();
        await WireService(factory, () => wire, recorder).ReconcileOutstandingAsync();
        var persisted = (await new FlowPaymentAttemptRepository(factory).GetLatestAsync(attempt.StoreId, attempt.InvoiceId))!;
        foreach (var field in new[] { "chain family", "chain ID", "token address", "symbol", "decimals", "recipient" })
            Assert.Contains($"{field} (missing)", persisted.Error);
        Assert.True(persisted.Error!.Length <= 512);
        Assert.Empty(recorder.Payments);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task PreviouslyRejectedUnreservedAttemptCanRecoverThroughPollingExactlyOnce(int usd)
    {
        var factory = TestDbContextFactory.Create();
        using var connection = factory.OwnedConnection;
        var attempt = Attempt("existing-attempt-1", "existing-flow", testnet: true);
        attempt.RequestedUsd = usd;
        var original = JsonNode.Parse(attempt.CreationRequest)!;
        original["amount"] = usd.ToString(CultureInfo.InvariantCulture);
        attempt.CreationRequest = original.ToJsonString();
        attempt.Error = "Settlement asset, network, token, precision, or destination does not match the original profile.";
        var repository = new FlowPaymentAttemptRepository(factory);
        await repository.AddAsync(attempt);
        var wire = ProfileRead(attempt, true);
        wire["settlement"]!["amount"] = (usd * 1_000_000).ToString(CultureInfo.InvariantCulture);
        var recorder = new FakePaymentRecorder();

        await WireService(factory, () => wire, recorder).ReconcileOutstandingAsync();
        await WireService(factory, () => wire, recorder).ReconcileOutstandingAsync();
        await WireService(factory, () => wire, recorder).ReconcileAsync(attempt.StoreId, attempt.FlowId!);

        var payment = Assert.Single(recorder.Payments);
        Assert.Equal((decimal)usd, payment.Evidence.TokenAmount);
        Assert.Equal(attempt.Id, payment.Attempt.Id);
        var saved = Assert.Single(await repository.ListAsync(attempt.StoreId, attempt.InvoiceId));
        Assert.Equal(FlowAttemptState.Settled, saved.State);
        Assert.Equal(attempt.CreationRequest, saved.CreationRequest);
        Assert.Equal(attempt.AttemptNumber, saved.AttemptNumber);
        Assert.Null(saved.Error);
        Assert.Equal((decimal)usd, saved.SettlementAmount);
    }

    private static JsonNode ProfileRead(FlowPaymentAttempt attempt, bool testnet)
    {
        // Schema-derived fixtures only; neither is a captured staging response.
        var wire = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Dynamic",
            testnet ? "flow-read-base-sepolia.json" : "flow-read.json")))!;
        var request = JsonSerializer.Deserialize<FlowPaymentLinkRequest>(attempt.CreationRequest)!;
        wire["id"] = attempt.FlowId;
        wire["amount"] = request.Amount;
        wire["memo"]!["invoiceId"] = attempt.InvoiceId;
        wire["memo"]!["paymentAttemptId"] = attempt.Id;
        wire["settlementConfig"] = JsonSerializer.SerializeToNode(request.SettlementConfig);
        wire["destinationConfig"] = JsonSerializer.SerializeToNode(request.DestinationConfig);
        wire["settlement"]!["toAddress"] = request.DestinationConfig.Destinations[0].Identifier;
        wire["settlement"]!["amount"] = (attempt.RequestedUsd * 1_000_000m).ToString("0", CultureInfo.InvariantCulture);
        if (testnet) AttachUsdQuote(wire, request);
        return wire;
    }

    private static void AttachUsdQuote(JsonNode wire, FlowPaymentLinkRequest request)
    {
        var token = request.SettlementConfig.Settlements[0];
        wire["amount"] = request.Amount;
        wire["currency"] = request.Currency;
        wire["quoteVersion"] = 1;
        wire["quote"] = JsonSerializer.SerializeToNode(new FlowQuoteEvidence
        {
            Version = 1, ToChainName = token.ChainName, ToChainId = token.ChainId, ToToken = token.TokenAddress,
            ToAmount = (decimal.Parse(request.Amount, CultureInfo.InvariantCulture) * 1_000_000m).ToString("0", CultureInfo.InvariantCulture),
            ToTokenInfo = new DynamicTokenInfo { Symbol = token.Symbol, Decimals = token.TokenDecimals }
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    private static FlowReconciliationService WireService(TestDbContextFactory factory, Func<JsonNode> wire, FakePaymentRecorder recorder) =>
        new(new FlowPaymentAttemptRepository(factory), new FakeConfigurations(TestData.Config()),
            new FlowApiClient(new HttpClient(new WireReadHandler(wire))), recorder,
            new FakeTimeProvider(Now), NullLogger<FlowReconciliationService>.Instance, receiptVerifier: new FakeReceiptVerifier());

    private sealed class WireReadHandler(Func<JsonNode> wire) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Contains("/server/", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(wire().ToJsonString()) });
        }
    }

    [Theory]
    [InlineData("flow")]
    [InlineData("environment")]
    [InlineData("memo")]
    [InlineData("config")]
    [InlineData("chain")]
    [InlineData("mint")]
    [InlineData("destination")]
    public async Task WrongBindingAssetNetworkOrDestinationCannotCredit(string wrongField)
    {
        var factory = TestDbContextFactory.Create();
        var attempt = await SeedAttempt(factory);
        var snapshot = Snapshot(attempt, wrongField: wrongField);
        var recorder = new FakePaymentRecorder();
        var service = Service(factory, Client(snapshot), recorder);

        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);

        Assert.Empty(recorder.Payments);
        var persisted = await new FlowPaymentAttemptRepository(factory).GetByFlowIdAsync("store", "flow-1");
        Assert.Equal(FlowAttemptState.Created, persisted!.State);
        Assert.NotNull(persisted.Error);
    }

    [Theory]
    [InlineData("4.999999", "4999999")]
    [InlineData("25.000000", "25000000")]
    [InlineData("30.500000", "30500000")]
    public async Task ExactUnderFullAndOverpaymentAmountsArePreserved(string amount, string atomic)
    {
        var factory = TestDbContextFactory.Create();
        var attempt = await SeedAttempt(factory);
        var recorder = new FakePaymentRecorder();
        var service = Service(factory, Client(Snapshot(attempt, amount: amount, atomic: atomic)), recorder);

        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);

        var payment = Assert.Single(recorder.Payments);
        Assert.Equal(amount, payment.Evidence.Amount);
        Assert.Equal(atomic, payment.Evidence.AmountAtomic);
        Assert.Equal(decimal.Parse(amount, CultureInfo.InvariantCulture), payment.Evidence.TokenAmount);
        Assert.Equal(25m, payment.Attempt.RequestedUsd);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyPrincipalStaysExactButFeeBearingAttributionIsHeld(bool legacy)
    {
        var factory = TestDbContextFactory.Create();
        using var connection = factory.OwnedConnection;
        var attempt = Attempt("attempt-1", "flow-1");
        var request = JsonNode.Parse(attempt.CreationRequest)!;
        if (legacy) request.AsObject().Remove("pegStablecoins");
        else request["feeConfig"] = JsonNode.Parse($$"""{"recipients":[{"walletAddress":"{{TestData.Config().SolanaDestinationAddress}}","percentage":0.002}]}""");
        attempt.CreationRequest = request.ToJsonString();
        var original = attempt.CreationRequest;
        var repository = new FlowPaymentAttemptRepository(factory);
        await repository.AddAsync(attempt);
        var recorder = new FakePaymentRecorder();
        // A separate fee must not fill this one-atomic-unit shortfall.
        var service = Service(factory, Client(Snapshot(attempt, amount: "24.999999", atomic: "24999999")), recorder);
        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);
        await service.ReconcileOutstandingAsync();
        if (!legacy)
        {
            Assert.Empty(recorder.Payments);
            var held = (await repository.GetLatestAsync(attempt.StoreId, attempt.InvoiceId))!;
            Assert.Equal(ReceiptReason.MerchantFeeAttributionUnsupported, held.VerificationReason);
            Assert.Equal("24999999", held.ReportedAmountAtomic);
            Assert.Null(held.VerifiedAmountAtomic);
            Assert.Equal(original, held.CreationRequest);
            return;
        }
        var payment = Assert.Single(recorder.Payments);
        Assert.Equal(24.999999m, payment.Evidence.TokenAmount);
        Assert.Equal("24999999", payment.Evidence.AmountAtomic);
        Assert.Equal(25m, payment.Attempt.RequestedUsd);
        Assert.Equal("tx-1", payment.Evidence.TransactionId);
        var persisted = (await repository.GetLatestAsync(attempt.StoreId, attempt.InvoiceId))!;
        Assert.Equal(original, persisted.CreationRequest);
        Assert.Equal("24999999", persisted.SettlementAmountAtomic);
        Assert.Equal(24.999999m, persisted.SettlementAmount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.0000001")]
    [InlineData("1e2")]
    public async Task MissingInvalidOrExcessPrecisionAmountCannotCredit(string? amount)
    {
        var factory = TestDbContextFactory.Create();
        var attempt = await SeedAttempt(factory);
        var recorder = new FakePaymentRecorder();
        var service = Service(factory, Client(Snapshot(attempt, amount: amount, atomic: null)), recorder);

        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);

        Assert.Empty(recorder.Payments);
    }

    [Theory]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("pending")]
    [InlineData("blocked")]
    [InlineData("review")]
    [InlineData("approved")]
    [InlineData("future_safe")]
    [InlineData("CLEARED")]
    public async Task UnsafeRiskCannotBeEnabledByStoreAllowlist(string risk)
    {
        var factory = TestDbContextFactory.Create();
        var attempt = await SeedAttempt(factory);
        var config = TestData.Config();
        config.AcceptedRiskStates = risk;
        var recorder = new FakePaymentRecorder();
        var service = new FlowReconciliationService(new FlowPaymentAttemptRepository(factory),
            new FakeConfigurations(config), Client(Snapshot(attempt, risk: risk)), recorder,
            new FakeTimeProvider(Now), NullLogger<FlowReconciliationService>.Instance, receiptVerifier: new FakeReceiptVerifier());

        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);

        Assert.Empty(recorder.Payments);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("broadcasted")]
    [InlineData("future_success")]
    [InlineData("SOURCE_CONFIRMED")]
    public async Task UnconfirmedOrUnknownExecutionCannotCredit(string? executionStatus)
    {
        var factory = TestDbContextFactory.Create();
        var attempt = await SeedAttempt(factory);
        var recorder = new FakePaymentRecorder();
        var client = Client(Snapshot(attempt, executionStatus: executionStatus));

        await Service(factory, client, recorder).ReconcileAsync(attempt.StoreId, attempt.FlowId!);

        Assert.Empty(recorder.Payments);
    }

    [Fact]
    public async Task LegacyApprovedPolicyRequiresExplicitOptInToCleared()
    {
        var factory = TestDbContextFactory.Create();
        var attempt = await SeedAttempt(factory);
        var config = TestData.Config();
        config.AcceptedRiskStates = "approved";
        var recorder = new FakePaymentRecorder();
        var service = new FlowReconciliationService(new FlowPaymentAttemptRepository(factory),
            new FakeConfigurations(config), Client(Snapshot(attempt, risk: "cleared")), recorder,
            new FakeTimeProvider(Now), NullLogger<FlowReconciliationService>.Instance, receiptVerifier: new FakeReceiptVerifier());

        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);
        Assert.Empty(recorder.Payments);
        config.AcceptedRiskStates = "cleared";
        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);
        Assert.Single(recorder.Payments);
    }

    [Fact]
    public async Task AtomicAmountMustAgreeWithDecimalEvidence()
    {
        var factory = TestDbContextFactory.Create();
        var attempt = await SeedAttempt(factory);
        var recorder = new FakePaymentRecorder();
        var service = Service(factory, Client(Snapshot(attempt, atomic: "25000001")), recorder);

        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);

        Assert.Empty(recorder.Payments);
    }

    [Fact]
    public async Task LateSettlementAfterLocalAndProviderExpiryCanBeRecovered()
    {
        var factory = TestDbContextFactory.Create();
        var attempt = await SeedAttempt(factory);
        attempt.ExpiresAt = Now.AddMinutes(-20);
        attempt.ProviderExpiresAt = Now.AddMinutes(-15);
        await new FlowPaymentAttemptRepository(factory).UpdateAsync(attempt);
        var completedAt = Now.AddMinutes(-10);
        var recorder = new FakePaymentRecorder();
        var service = Service(factory, Client(Snapshot(attempt, flowStatus: "expired", completedAt: completedAt)), recorder);

        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);

        var payment = Assert.Single(recorder.Payments);
        Assert.Equal(completedAt, payment.Evidence.ReceivedAt);
        // BTCPay, not this service, decides its normal PaidLate transition.
        Assert.Equal(FlowAttemptState.Settled, payment.Attempt.State);
    }

    [Fact]
    public async Task OutstandingPassRecoversMultipleAttemptsAfterMissedNotificationsAndRestart()
    {
        var factory = TestDbContextFactory.Create();
        var first = await SeedAttempt(factory, "attempt-1", "flow-1");
        var second = await SeedAttempt(factory, "attempt-2", "flow-2");
        var snapshots = new[] { first, second }.ToDictionary(a => a.FlowId!, a => Snapshot(a, transactionId: "tx-" + a.Id));
        var client = new FakeFlowApiClient { FlowHandler = id => Task.FromResult(snapshots[id]) };
        var recorder = new FakePaymentRecorder();
        var restarted = Service(factory, client, recorder);

        await restarted.ReconcileOutstandingAsync();

        Assert.Equal(2, recorder.Payments.Count);
        Assert.Contains(recorder.Payments, p => p.Attempt.Id == first.Id);
        Assert.Contains(recorder.Payments, p => p.Attempt.Id == second.Id);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task FailedOrCancelledFlowWithContradictorySettlementRemainsUnresolved(string status)
    {
        var factory = TestDbContextFactory.Create();
        var attempt = await SeedAttempt(factory);
        var recorder = new FakePaymentRecorder();
        var service = Service(factory, Client(Snapshot(attempt, flowStatus: status)), recorder);

        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);

        Assert.Empty(recorder.Payments);
        var persisted = await new FlowPaymentAttemptRepository(factory).GetByFlowIdAsync("store", "flow-1");
        Assert.Equal(FlowAttemptState.Created, persisted!.State);
    }

    [Fact]
    public async Task ChangedTransactionOrAmountAfterReservationCannotDoubleCreditAttempt()
    {
        var factory = TestDbContextFactory.Create();
        var attempt = await SeedAttempt(factory);
        var snapshot = Snapshot(attempt);
        var client = new FakeFlowApiClient { FlowHandler = _ => Task.FromResult(snapshot) };
        var recorder = new FakePaymentRecorder { Result = FlowPaymentRecordResult.Conflict };
        var service = Service(factory, client, recorder);
        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);

        snapshot = Snapshot(attempt, transactionId: "tx-other");
        recorder.Result = FlowPaymentRecordResult.Recorded;
        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);

        Assert.Single(recorder.Payments);
    }

    [Fact]
    public async Task ReservedTerminalResponseRotatesPollingAndCanStillFinalizeValidSettlement()
    {
        var factory = TestDbContextFactory.Create();
        var attempt = await SeedAttempt(factory);
        var repository = new FlowPaymentAttemptRepository(factory);
        attempt.SettlementTransactionId = "tx-1";
        attempt.SettlementAmountAtomic = "25000000";
        attempt.SettlementAmount = 25m;
        Assert.True(await repository.ReserveSettlementAsync(attempt, FakeReceiptVerifier.ReservationProof(attempt)));
        var snapshot = Snapshot(attempt, flowStatus: "cancelled");
        var client = new FakeFlowApiClient { FlowHandler = _ => Task.FromResult(snapshot) };
        var recorder = new FakePaymentRecorder();
        var service = Service(factory, client, recorder);

        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);

        var reserved = await repository.GetByFlowIdAsync(attempt.StoreId, attempt.FlowId!);
        Assert.Equal(FlowAttemptState.Created, reserved!.State);
        Assert.Equal(Now, reserved.LastReconciledAt);
        Assert.Equal("tx-1", reserved.SettlementTransactionId);

        snapshot = Snapshot(attempt);
        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);
        Assert.Single(recorder.Payments);
        Assert.Equal(FlowAttemptState.Settled,
            (await repository.GetByFlowIdAsync(attempt.StoreId, attempt.FlowId!))!.State);
    }

    [Fact]
    public async Task ReservationConflictRecordsRetryTimestampAndDiagnostic()
    {
        var factory = TestDbContextFactory.Create();
        var attempt = await SeedAttempt(factory);
        var repository = new FlowPaymentAttemptRepository(factory);
        attempt.SettlementTransactionId = "tx-original";
        attempt.SettlementAmountAtomic = "25000000";
        attempt.SettlementAmount = 25m;
        Assert.True(await repository.ReserveSettlementAsync(attempt, FakeReceiptVerifier.ReservationProof(attempt)));
        var recorder = new FakePaymentRecorder();
        var service = Service(factory, Client(Snapshot(attempt, transactionId: "tx-other")), recorder);

        await service.ReconcileAsync(attempt.StoreId, attempt.FlowId!);

        Assert.Empty(recorder.Payments);
        var persisted = await repository.GetByFlowIdAsync(attempt.StoreId, attempt.FlowId!);
        Assert.Equal(Now, persisted!.LastReconciledAt);
        Assert.Contains("reservation", persisted.Error);
    }

    [Fact]
    public void BtcPayPaymentRecordRetainsAssetEvidenceAndExactPrecision()
    {
        var handler = new FireblocksPaymentMethodHandler(null!);
        var invoice = new InvoiceEntity { Id = "invoice", StoreId = "store", Currency = "USD", Price = 25m };
        invoice.AddRate(new CurrencyPair("USDC", "USD"), 1m);
        invoice.SetPaymentPrompt(handler.PaymentMethodId, new PaymentPrompt
        {
            ParentEntity = invoice,
            PaymentMethodId = handler.PaymentMethodId,
            Currency = "USD",
            Destination = "https://pay.dynamic.test/flow",
            Divisibility = 2
        });
        var attempt = Attempt("attempt-1", "flow-1");
        var evidence = new FlowSettlementEvidence(
            "solana-transaction", "25.000001", "25000001", 25.000001m, Now,
            FireblocksStoreConfig.UsdcMint, Now.AddMinutes(-1));

        var proof = FakeReceiptVerifier.Proof(attempt, evidence);
        var data = BtcPayFlowPaymentRecorder.CreatePaymentData(invoice, attempt, evidence, handler, proof);

        Assert.Equal("solana-transaction", data.Id);
        Assert.Equal("invoice", data.InvoiceDataId);
        Assert.Equal("USDC", data.Currency);
        Assert.Equal(25.000001m, data.Amount);
        Assert.Equal(PaymentStatus.Settled, data.Status);
        var payment = data.GetBlob();
        Assert.Equal(FireblocksStoreConfig.UsdcMint, payment.Destination);
        Assert.Equal(6, payment.Divisibility);
        var details = payment.GetDetails<FireblocksPaymentDetails>(handler);
        Assert.Equal("25.000001", details.Amount);
        Assert.Equal("25000001", details.AmountAtomic);
        Assert.Equal(25m, details.RequestedUsd);
        Assert.Equal("SOL", details.Network);
        Assert.Equal("101", details.ChainId);
        Assert.Equal(FireblocksStoreConfig.UsdcMint, details.TokenAddress);
        Assert.Equal(attempt.Id, details.AttemptId);
        Assert.Equal(attempt.FlowId, details.FlowId);
        Assert.True(BtcPayFlowPaymentRecorder.IsMatchingPayment(payment, attempt, evidence, handler, proof));
        Assert.False(BtcPayFlowPaymentRecorder.IsMatchingPayment(
            payment, Attempt("attempt-2", "flow-2"), evidence, handler, proof));
        Assert.False(BtcPayFlowPaymentRecorder.IsMatchingPayment(
            payment, attempt, evidence with { AmountAtomic = "1", TokenAmount = 0.000001m }, handler, proof));
    }

    private static FlowReconciliationService Service(
        TestDbContextFactory factory,
        FakeFlowApiClient client,
        FakePaymentRecorder recorder) =>
        new(new FlowPaymentAttemptRepository(factory), new FakeConfigurations(TestData.Config()), client, recorder,
            new FakeTimeProvider(Now), NullLogger<FlowReconciliationService>.Instance, receiptVerifier: new FakeReceiptVerifier());

    private static FakeFlowApiClient Client(FlowSnapshot snapshot) =>
        new() { FlowHandler = _ => Task.FromResult(snapshot) };

    private static async Task<FlowPaymentAttempt> SeedAttempt(
        TestDbContextFactory factory,
        string id = "attempt-1",
        string flowId = "flow-1", bool testnet = false)
    {
        var attempt = Attempt(id, flowId, testnet);
        await new FlowPaymentAttemptRepository(factory).AddAsync(attempt);
        return attempt;
    }

    private static FlowPaymentAttempt Attempt(string id, string flowId, bool testnet = false)
    {
        var config = TestData.Config();
        config.UseBaseSepoliaTestnet = testnet;
        if (testnet) config.SolanaDestinationAddress = "0xABCDEFabcdefABCDEFabcdefABCDEFabcdefABCD";
        return new FlowPaymentAttempt
        {
            Id = id,
            StoreId = "store",
            InvoiceId = "invoice",
            AttemptNumber = int.Parse(id[^1..]),
            CreatedAt = Now.AddMinutes(-15),
            ExpiresAt = Now.AddMinutes(-1),
            ApiEndpoint = config.ApiEndpoint,
            EnvironmentId = config.EnvironmentId,
            RequestedUsd = 25m,
            CreationRequest = System.Text.Json.JsonSerializer.Serialize(
                FlowPaymentRequestFactory.Create(config, "invoice", id, 25m, 900)),
            State = FlowAttemptState.Created,
            FlowId = flowId,
            PaymentUrl = "https://pay.dynamic.test/flow"
        };
    }

    private static FlowSnapshot Snapshot(
        FlowPaymentAttempt attempt,
        string? wrongField = null,
        string settlementStatus = "completed",
        string risk = "cleared",
        string flowStatus = "pending",
        string? amount = "25.000000",
        string? atomic = "25000000",
        string transactionId = "tx-1",
        DateTimeOffset? completedAt = null,
        string? executionStatus = "source_confirmed")
    {
        var request = System.Text.Json.JsonSerializer.Deserialize<FlowPaymentLinkRequest>(attempt.CreationRequest)!;
        Assert.True(FlowPaymentRequestFactory.TryGetProfile(request, out var config));
        config.SolanaDestinationAddress = request.DestinationConfig.Destinations[0].Identifier;
        var snapshot = new FlowSnapshot
        {
            Id = wrongField == "flow" ? "flow-other" : attempt.FlowId,
            EnvironmentId = wrongField == "environment" ? "env_other" : attempt.EnvironmentId,
            Mode = "payment",
            Status = flowStatus,
            RequestedAmount = request.Amount,
            Currency = request.Currency,
            QuoteVersion = 1,
            Quote = new FlowQuoteEvidence
            {
                Version = 1, ToChainName = config.ChainName, ToChainId = config.ChainId, ToToken = config.TokenAddress,
                ToAmount = (attempt.RequestedUsd * 1_000_000m).ToString("0", CultureInfo.InvariantCulture)
            },
            Memo = new FlowMemo
            {
                InvoiceId = attempt.InvoiceId,
                PaymentAttemptId = wrongField == "memo" ? "attempt-other" : attempt.Id
            },
            SettlementConfig = wrongField == "config"
                ? new FlowSettlementConfig
                {
                    Settlements =
                    [
                        new FlowSettlement
                        {
                            ChainName = "SOL", ChainId = "101", Symbol = "USDC",
                            TokenAddress = "different-mint", TokenDecimals = 6
                        }
                    ]
                }
                : request.SettlementConfig,
            DestinationConfig = request.DestinationConfig,
            Execution = new FlowExecutionStatus { Status = executionStatus },
            Settlement = new FlowSettlementStatus
            {
                Status = settlementStatus,
                Amount = amount,
                AmountAtomic = atomic,
                TransactionId = transactionId,
                Destination = wrongField == "destination" ? "wrong-destination" : config.SolanaDestinationAddress,
                ChainName = wrongField == "chain" ? "ETH" : config.ChainName,
                ChainId = wrongField == "chain" ? "1" : config.ChainId,
                Symbol = "USDC",
                TokenAddress = wrongField == "mint" ? "wrong-mint" : config.TokenAddress,
                TokenDecimals = 6,
                CompletedAt = completedAt
            },
            Risk = new FlowRiskStatus { Status = risk }
        };
        return snapshot;
    }

    private sealed class FakeConfigurations(FireblocksStoreConfig config) : IFlowStoreConfigurationProvider
    {
        public Task<FireblocksStoreConfig?> GetAsync(string storeId, CancellationToken cancellationToken = default) =>
            Task.FromResult<FireblocksStoreConfig?>(config);
    }

    private sealed class FakePaymentRecorder : IFlowPaymentRecorder
    {
        public List<(FlowPaymentAttempt Attempt, FlowSettlementEvidence Evidence)> Payments { get; } = [];
        public FlowPaymentRecordResult Result { get; set; } = FlowPaymentRecordResult.Recorded;

        public Task<FlowPaymentRecordResult> RecordAsync(
            FlowPaymentAttempt attempt,
            FlowSettlementEvidence evidence,
            SolanaReceiptProof? proof,
            CancellationToken cancellationToken = default)
        {
            Payments.Add((attempt, evidence));
            return Task.FromResult(Result);
        }
    }
}
