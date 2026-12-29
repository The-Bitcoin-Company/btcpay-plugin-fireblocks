using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using BTCPayServer;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using BTCPayServer.Plugins.Fireblocks.Payments;
using BTCPayServer.Rating;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public sealed class BaseSepoliaUsdSettlementTests(ResetDatabase database) : IClassFixture<ResetDatabase>
{
    [Fact]
    public async Task MissingMetadataAndNonParUsdPaymentRecoverSameInvoiceExactlyOnceThroughRealRecorder()
    {
        await using var scenario = await Scenario.Create(database);
        var received = 0;
        using var subscription = scenario.Events.Subscribe<InvoiceEvent>(e =>
        {
            if (e.Name == InvoiceEvent.ReceivedPayment) received++;
        });
        await scenario.Service().ReconcileOutstandingAsync();
        await scenario.Service().ReconcileOutstandingAsync();
        await scenario.Service().ReconcileAsync(scenario.StoreId, scenario.Payment.FlowId!);
        await using var db = database.Stores.CreateContext();
        var row = Assert.Single(await db.Payments.Where(p => p.InvoiceDataId == scenario.Payment.InvoiceId).ToArrayAsync());
        Assert.Equal("USD", row.Currency);
        Assert.Equal(2m, row.Amount);
        var details = row.GetBlob().GetDetails<FireblocksPaymentDetails>(scenario.Handler);
        Assert.Equal("2.004137", details.Amount);
        Assert.Equal("2004137", details.AmountAtomic);
        Assert.Equal(2m, details.CreditedUsd);
        Assert.Equal("USDC", details.Asset);
        Assert.Equal(6, details.TokenDecimals);
        Assert.Equal(2, row.GetBlob().Divisibility);
        var invoice = await scenario.Invoices.GetInvoice(scenario.Payment.InvoiceId);
        Assert.Equal(0m, invoice.GetPaymentPrompt(scenario.Handler.PaymentMethodId)!.Calculate().Due);
        Assert.False(invoice.IsUnderPaid);
        Assert.False(invoice.IsOverPaid);
        var persisted = (await scenario.Repository.GetLatestAsync(scenario.StoreId, scenario.Payment.InvoiceId))!;
        Assert.Equal(FlowAttemptState.Settled, persisted.State);
        Assert.Equal(2.004137m, persisted.SettlementAmount);
        Assert.Equal(scenario.Payment.Id, persisted.Id);
        Assert.Equal(scenario.Payment.CreationRequest, persisted.CreationRequest);
        Assert.Equal(1, received);

        // Simulate a crash after host payment insertion but before finalization.
        await using (var flow = database.CreateDbContext())
            await flow.PaymentAttempts.Where(a => a.Id == persisted.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.State, FlowAttemptState.Created));
        await scenario.Service().ReconcileOutstandingAsync();
        Assert.Single(await db.Payments.AsNoTracking().Where(p => p.InvoiceDataId == scenario.Payment.InvoiceId).ToArrayAsync());
        Assert.Equal(FlowAttemptState.Settled, (await scenario.Repository.GetLatestAsync(scenario.StoreId, scenario.Payment.InvoiceId))!.State);
        Assert.Equal(1, received);
    }

    [Theory]
    [InlineData("symbol")]
    [InlineData("decimals")]
    [InlineData("empty-symbol")]
    [InlineData("family")]
    [InlineData("network")]
    [InlineData("contract")]
    [InlineData("recipient")]
    [InlineData("currency")]
    [InlineData("requested-amount")]
    [InlineData("deposit")]
    [InlineData("underpayment")]
    [InlineData("quote-missing")]
    [InlineData("quote-malformed")]
    [InlineData("quote-version-malformed")]
    [InlineData("quote-target-missing")]
    [InlineData("quote-stale")]
    [InlineData("quote-version-missing")]
    [InlineData("quote-family")]
    [InlineData("quote-network")]
    [InlineData("quote-contract")]
    [InlineData("quote-symbol")]
    [InlineData("quote-decimals")]
    [InlineData("risk")]
    [InlineData("transaction")]
    public async Task ContradictoryOrInsufficientEvidenceCannotReserveOrCredit(string fault)
    {
        await using var scenario = await Scenario.Create(database);
        var wire = scenario.Wire;
        switch (fault)
        {
            case "symbol": wire["settlement"]!["toTokenInfo"] = new JsonObject { ["symbol"] = "USDT" }; break;
            case "empty-symbol": wire["settlement"]!["toTokenInfo"] = new JsonObject { ["symbol"] = "" }; break;
            case "decimals": wire["settlement"]!["toTokenInfo"] = new JsonObject { ["decimals"] = 18 }; break;
            case "family": wire["toChainName"] = "SOL"; break;
            case "network": wire["settlement"]!["toChainId"] = "8453"; break;
            case "contract": wire["settlement"]!["toToken"] = "0x833589fCD6eDb6E08f4c7C32D4f71b54bdA02913"; break;
            case "recipient": wire["settlement"]!["toAddress"] = "0x2222222222222222222222222222222222222222"; break;
            case "currency": wire["currency"] = "SETTLEMENT_TOKEN"; break;
            case "requested-amount": wire["amount"] = "1.99"; break;
            case "deposit": wire["mode"] = "deposit"; break;
            // One atomic unit under its USD quote is underpayment, even though
            // 2.004136 tokens exceed the numeric USD amount. No tolerance applies.
            case "underpayment": wire["settlement"]!["amount"] = "2004136"; break;
            case "quote-missing": wire.AsObject().Remove("quote"); break;
            case "quote-malformed": wire["quote"] = new JsonArray(); break;
            case "quote-version-malformed": wire["quoteVersion"] = "invalid"; break;
            case "quote-target-missing": wire["quote"]!.AsObject().Remove("toAmount"); break;
            case "quote-stale": wire["quote"]!["version"] = 2; break;
            case "quote-version-missing": wire.AsObject().Remove("quoteVersion"); break;
            case "quote-family": wire["quote"]!["toChainName"] = "SOL"; break;
            case "quote-network": wire["quote"]!["toChainId"] = "8453"; break;
            case "quote-contract": wire["quote"]!["toToken"] = "0x2222222222222222222222222222222222222222"; break;
            case "quote-symbol": wire["quote"]!["toTokenInfo"] = new JsonObject { ["symbol"] = "USDT" }; break;
            case "quote-decimals": wire["quote"]!["toTokenInfo"] = new JsonObject { ["decimals"] = 18 }; break;
            case "risk": wire["riskState"] = "review"; break;
            case "transaction": wire.AsObject().Remove("settlementTxHash"); break;
        }
        await scenario.Service().ReconcileOutstandingAsync();
        var persisted = (await scenario.Repository.GetLatestAsync(scenario.StoreId, scenario.Payment.InvoiceId))!;
        Assert.Equal(FlowAttemptState.Created, persisted.State);
        Assert.Null(persisted.SettlementTransactionId);
        Assert.Null(persisted.SettlementAmount);
        Assert.False(string.IsNullOrEmpty(persisted.Error));
        Assert.True(persisted.Error!.Length <= 512);
        await using var host = database.Stores.CreateContext();
        Assert.False(await host.Payments.AnyAsync(p => p.InvoiceDataId == scenario.Payment.InvoiceId));
        Assert.True((await scenario.Invoices.GetInvoice(scenario.Payment.InvoiceId)).IsUnderPaid);
    }

    [Fact]
    public async Task AuthoritativeQuoteCanBeBelowNumericUsdWithoutUsingUsdEstimate()
    {
        await using var scenario = await Scenario.Create(database);
        scenario.Wire["quote"]!["toAmount"] = "1990000";
        scenario.Wire["settlement"]!["amount"] = "1990000";
        scenario.Wire["settlement"]!["amountUsd"] = "0.01"; // must not decide credit
        // Optional quote labels may be absent; the only configured and delivered
        // asset is independently verified as the canonical Base Sepolia token.
        scenario.Wire["quote"]!.AsObject().Remove("toChainName");
        scenario.Wire["quote"]!.AsObject().Remove("toChainId");
        scenario.Wire["quote"]!.AsObject().Remove("toToken");
        await scenario.Service().ReconcileOutstandingAsync();
        await using var host = database.Stores.CreateContext();
        var payment = Assert.Single(await host.Payments.Where(p => p.InvoiceDataId == scenario.Payment.InvoiceId).ToArrayAsync());
        Assert.Equal("USD", payment.Currency);
        Assert.Equal(2m, payment.Amount);
        Assert.Equal("1.99", payment.GetBlob().GetDetails<FireblocksPaymentDetails>(scenario.Handler).Amount);
    }

    [Fact]
    public async Task RecorderRejectsUnboundUsdCredit()
    {
        await using var scenario = await Scenario.Create(database);
        var evidence = new FlowSettlementEvidence("tx", "2.004137", "2004137", 2.004137m, DateTimeOffset.UtcNow,
            scenario.Config.SolanaDestinationAddress, null, CreditedUsd: 99m);
        Assert.Equal(FlowPaymentRecordResult.Conflict, await scenario.Recorder.RecordAsync(scenario.Payment, evidence, null));
        await using var host = database.Stores.CreateContext();
        Assert.False(await host.Payments.AnyAsync(p => p.InvoiceDataId == scenario.Payment.InvoiceId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyExactParCreditRecoversWithoutDoubleCreditButNonParLegacyRateIsNotAssumed(bool parRate)
    {
        await using var scenario = await Scenario.Create(database, parRate);
        scenario.Wire["quote"]!["toAmount"] = "2000000";
        scenario.Wire["settlement"]!["amount"] = "2000000";
        var transaction = scenario.Wire["settlementTxHash"]!.GetValue<string>();
        var oldDetails = new FireblocksPaymentDetails
        {
            AttemptId = scenario.Payment.Id, FlowId = scenario.Payment.FlowId!, TransactionId = transaction,
            Asset = "USDC", Network = "EVM", ChainId = "84532", TokenAddress = FireblocksStoreConfig.BaseSepoliaUsdc,
            TokenDecimals = 6, Amount = "2", AmountAtomic = "2000000", RequestedUsd = 2m,
            Destination = scenario.Config.SolanaDestinationAddress
        };
        var blob = new PaymentBlob { Destination = scenario.Config.SolanaDestinationAddress, Divisibility = 6 }
            .SetDetails(scenario.Handler, oldDetails);
        await using var host = database.Stores.CreateContext();
        host.Payments.Add(new PaymentData
        {
            Id = transaction, InvoiceDataId = scenario.Payment.InvoiceId, Currency = "USDC", Amount = 2m,
            Created = DateTimeOffset.UtcNow, Status = PaymentStatus.Settled
        }.SetBlob(scenario.Handler.PaymentMethodId, blob));
        await host.SaveChangesAsync();
        await scenario.Service().ReconcileOutstandingAsync();
        var attempt = (await scenario.Repository.GetLatestAsync(scenario.StoreId, scenario.Payment.InvoiceId))!;
        Assert.Equal(parRate ? FlowAttemptState.Settled : FlowAttemptState.Created, attempt.State);
        var existing = Assert.Single(await host.Payments.AsNoTracking().Where(p => p.InvoiceDataId == scenario.Payment.InvoiceId).ToArrayAsync());
        Assert.Equal("USDC", existing.Currency);
        Assert.Equal(2m, existing.Amount);
        Assert.Null(existing.GetBlob().GetDetails<FireblocksPaymentDetails>(scenario.Handler).CreditedUsd);
    }

    [Theory]
    [InlineData("[]", "\"bad\"")]
    [InlineData("{\"toAmount\":123}", "{}")]
    public void MalformedOptionalQuoteNeverChangesMainnetDeliveredEvidence(string quote, string version)
    {
        var wire = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Dynamic", "flow-read.json")))!;
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var original = wire.Deserialize<DynamicFlowResponse>(options)!.ToSnapshot("environment");
        wire["quote"] = JsonNode.Parse(quote);
        wire["quoteVersion"] = JsonNode.Parse(version);
        var changed = wire.Deserialize<DynamicFlowResponse>(options)!.ToSnapshot("environment");
        Assert.Null(changed.Quote);
        Assert.Null(changed.QuoteVersion);
        var expected = JsonSerializer.SerializeToNode(original)!;
        expected["Quote"] = null;
        expected["QuoteVersion"] = null;
        Assert.True(JsonNode.DeepEquals(expected, JsonSerializer.SerializeToNode(changed)));
    }

    private sealed class Scenario(ResetDatabase database) : IAsyncDisposable
    {
        public string StoreId { get; private set; } = Guid.NewGuid().ToString("N");
        public FireblocksPaymentMethodHandler Handler { get; } = new(null!);
        public FireblocksStoreConfig Config { get; } = TestData.Config();
        public FlowPaymentAttempt Payment { get; private set; } = null!;
        public JsonNode Wire { get; private set; } = null!;
        public EventAggregator Events { get; } = new(new BTCPayServer.Logging.Logs());
        public InvoiceRepository Invoices { get; private set; } = null!;
        public FlowPaymentAttemptRepository Repository { get; } = new(database);
        public BtcPayFlowPaymentRecorder Recorder { get; private set; } = null!;

        public static async Task<Scenario> Create(ResetDatabase database, bool legacyParRate = false)
        {
            var s = new Scenario(database);
            s.Config.UseBaseSepoliaTestnet = true;
            s.Config.SolanaDestinationAddress = "0x1111111111111111111111111111111111111111";
            var store = new StoreData { Id = s.StoreId, StoreName = "fixture", StoreWebsite = "", StoreBlob = "{}", DerivationStrategies = "{}" };
            store.SetPaymentMethodConfig(s.Handler.PaymentMethodId, s.Config.ToStorageToken(s.Handler.Serializer));
            var now = DateTimeOffset.UtcNow;
            s.Payment = new FlowPaymentAttempt
            {
                Id = "attempt-" + s.StoreId, StoreId = s.StoreId, InvoiceId = "invoice-" + s.StoreId, AttemptNumber = 1,
                CreatedAt = now, ExpiresAt = now.AddMinutes(15), ApiEndpoint = s.Config.ApiEndpoint, EnvironmentId = s.Config.EnvironmentId,
                RequestedUsd = 2m, State = FlowAttemptState.Created, FlowId = "flow-" + s.StoreId, CreationRequest = string.Empty,
                Error = "Settlement profile mismatch: symbol (missing), decimals (missing)."
            };
            var request = FlowPaymentRequestFactory.Create(s.Config, s.Payment.InvoiceId, s.Payment.Id, 2m, 900);
            s.Payment.CreationRequest = JsonSerializer.Serialize(request);
            var invoice = new InvoiceEntity
            {
                Id = s.Payment.InvoiceId, StoreId = s.StoreId, Version = InvoiceEntity.Lastest_Version,
                InvoiceTime = now, ExpirationTime = now.AddMinutes(15), MonitoringExpiration = now.AddHours(1), Currency = "USD", Price = 2m
            };
            // Existing invoices may have a legacy USDC rate. New direct USD credit
            // must not use it as a market conversion or rewrite it.
            invoice.AddRate(new CurrencyPair("USDC", "USD"), legacyParRate ? 1m : 0.75m);
            invoice.SetPaymentPrompt(s.Handler.PaymentMethodId, new PaymentPrompt
            {
                ParentEntity = invoice, PaymentMethodId = s.Handler.PaymentMethodId, Currency = "USD", Divisibility = 2,
                Destination = "https://pay.dynamic.test/fixture", Details = Newtonsoft.Json.Linq.JToken.FromObject(new FireblocksPaymentPromptDetails
                {
                    UseBaseSepoliaTestnet = true, AttemptId = s.Payment.Id, FlowId = s.Payment.FlowId,
                    PaymentUrl = "https://pay.dynamic.test/fixture", RequestedUsd = 2m, ExpiresAt = now.AddMinutes(15).ToUnixTimeSeconds()
                })
            });
            var row = new InvoiceData { Id = invoice.Id, StoreDataId = s.StoreId, Status = "New" };
            row.SetBlob(invoice);
            await using (var host = database.Stores.CreateContext())
            {
                host.Stores.Add(store);
                host.Invoices.Add(row);
                await host.SaveChangesAsync();
            }
            await s.Repository.AddAsync(s.Payment);
            s.Wire = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Dynamic", "reported-base-sepolia-usd-shape.json")))!;
            s.Wire["id"] = s.Payment.FlowId;
            s.Wire["memo"] = JsonSerializer.SerializeToNode(request.Memo);
            s.Wire["settlementConfig"] = JsonSerializer.SerializeToNode(request.SettlementConfig);
            s.Wire["destinationConfig"] = JsonSerializer.SerializeToNode(request.DestinationConfig);
            s.Wire["settlementTxHash"] = "fixture-settlement-" + s.StoreId;
            s.Wire["settlement"]!["completedAt"] = now.ToString("O");
            s.Invoices = new InvoiceRepository(database.Stores, s.Events);
            var payments = new PaymentService(s.Events, database.Stores, new PaymentMethodHandlerDictionary([s.Handler]), s.Invoices);
            s.Recorder = new BtcPayFlowPaymentRecorder(s.Invoices, payments, s.Handler, s.Events);
            return s;
        }

        public FlowReconciliationService Service()
        {
            var stores = new StoreRepository(database.Stores, new Newtonsoft.Json.JsonSerializerSettings(), Events, null!);
            return new FlowReconciliationService(Repository, new FlowStoreConfigurationProvider(stores, Handler),
                new FlowApiClient(new HttpClient(new ReadHandler(this))), Recorder, TimeProvider.System,
                NullLogger<FlowReconciliationService>.Instance, new FireblocksStoreGuard(database.Stores, database, new HttpContextAccessor()));
        }

        public async ValueTask DisposeAsync()
        {
            await using var flow = database.CreateDbContext();
            await flow.PaymentAttempts.Where(a => a.StoreId == StoreId).ExecuteDeleteAsync();
            await using var host = database.Stores.CreateContext();
            await host.Stores.Where(s => s.Id == StoreId).ExecuteDeleteAsync();
        }

        private sealed class ReadHandler(Scenario scenario) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(scenario.Config.ApiCredential, request.Headers.Authorization?.Parameter);
                Assert.Equal($"{scenario.Payment.ApiEndpoint}/server/{scenario.Payment.EnvironmentId}/flow/{scenario.Payment.FlowId}", request.RequestUri!.AbsoluteUri);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(scenario.Wire.ToJsonString()) });
            }
        }
    }
}
