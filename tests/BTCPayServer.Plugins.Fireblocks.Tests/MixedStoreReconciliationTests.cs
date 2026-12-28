using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BTCPayServer;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Controllers;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using BTCPayServer.Plugins.Fireblocks.Payments;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public sealed class MixedStoreReconciliationTests(ResetDatabase database) : IClassFixture<ResetDatabase>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    private readonly FireblocksPaymentMethodHandler handler = new(null!);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SepoliaWebhookUsesOwningStoreAndLeavesEnabledMainnetStoreUntouched(bool sharedEnvironment)
    {
        await using var scenario = await Scenario.Create(database, handler, sharedEnvironment);
        var mainnetBefore = await scenario.StoreSnapshot(scenario.Mainnet);
        var sepoliaBefore = await scenario.StoreSnapshot(scenario.Sepolia);
        var mainnetAttemptBefore = JToken.FromObject(await scenario.Attempt(scenario.Mainnet));
        var body = Event(scenario.Sepolia, "wrong-route");

        // Neither another store's route nor another store's signing secret may
        // authorize the Sepolia attempt, even in a shared provider environment.
        Assert.Equal(401, await Deliver(scenario, scenario.Mainnet, body, scenario.Sepolia.Config.WebhookSecret));
        Assert.Equal(401, await Deliver(scenario, scenario.Sepolia, body, scenario.Mainnet.Config.WebhookSecret));
        Assert.Equal(sharedEnvironment ? 200 : 400,
            await Deliver(scenario, scenario.Mainnet, body, scenario.Mainnet.Config.WebhookSecret));
        await scenario.Reconciliation.ReconcileAsync(scenario.Mainnet.Store.Id, scenario.Sepolia.Payment.FlowId!);
        Assert.Empty(scenario.Reads);
        Assert.Empty(scenario.Recorder.Payments);
        Assert.Equal(FlowAttemptState.Created, (await scenario.Attempt(scenario.Sepolia)).State);

        body = Event(scenario.Sepolia, "correct-route");
        Assert.Equal(200, await Deliver(scenario, scenario.Sepolia, body, scenario.Sepolia.Config.WebhookSecret));
        Assert.Equal(200, await Deliver(scenario, scenario.Sepolia, body, scenario.Sepolia.Config.WebhookSecret));
        var read = Assert.Single(scenario.Reads);
        Assert.Equal(scenario.Sepolia.Store.Id, read);
        var payment = Assert.Single(scenario.Recorder.Payments);
        Assert.Equal(scenario.Sepolia.Store.Id, payment.StoreId);
        Assert.Equal(scenario.Sepolia.Payment.InvoiceId, payment.InvoiceId);
        Assert.Equal("EVM", payment.Details.Network);
        Assert.Equal("84532", payment.Details.ChainId);
        Assert.Equal(FireblocksStoreConfig.BaseSepoliaUsdc, payment.Details.TokenAddress);
        Assert.Equal(FlowAttemptState.Settled, (await scenario.Attempt(scenario.Sepolia)).State);
        Assert.True(JToken.DeepEquals(mainnetAttemptBefore, JToken.FromObject(await scenario.Attempt(scenario.Mainnet))));
        Assert.Equal(mainnetBefore, await scenario.StoreSnapshot(scenario.Mainnet));
        Assert.Equal(sepoliaBefore, await scenario.StoreSnapshot(scenario.Sepolia));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "network")]
    [InlineData(true, "network")]
    [InlineData(false, "token")]
    [InlineData(true, "token")]
    [InlineData(false, "recipient")]
    [InlineData(true, "recipient")]
    public async Task MixedStorePollingUsesEachCredentialAndImmutableProfile(bool sharedEnvironment, string? wrong)
    {
        await using var scenario = await Scenario.Create(database, handler, sharedEnvironment);
        var mainnetBefore = await scenario.StoreSnapshot(scenario.Mainnet);
        var sepoliaBefore = await scenario.StoreSnapshot(scenario.Sepolia);
        var originalCreation = scenario.Sepolia.Payment.CreationRequest;
        if (wrong == "network") scenario.Sepolia.Wire["settlement"]!["toChainId"] = FireblocksStoreConfig.SolanaChainId;
        if (wrong == "token") scenario.Sepolia.Wire["settlement"]!["toToken"] = FireblocksStoreConfig.UsdcMint;
        if (wrong == "recipient") scenario.Sepolia.Wire["settlement"]!["toAddress"] = "0x2222222222222222222222222222222222222222";

        await scenario.Reconciliation.ReconcileOutstandingAsync();
        await scenario.Reconciliation.ReconcileOutstandingAsync();

        Assert.Contains(scenario.Sepolia.Store.Id, scenario.Reads);
        Assert.Contains(scenario.Mainnet.Store.Id, scenario.Reads);
        var mainnetPayment = Assert.Single(scenario.Recorder.Payments.Where(p => p.StoreId == scenario.Mainnet.Store.Id));
        Assert.Equal(scenario.Mainnet.Payment.InvoiceId, mainnetPayment.InvoiceId);
        Assert.Equal("SOL", mainnetPayment.Details.Network);
        Assert.Equal("101", mainnetPayment.Details.ChainId);
        Assert.Equal(FireblocksStoreConfig.UsdcMint, mainnetPayment.Details.TokenAddress);
        var sepolia = await scenario.Attempt(scenario.Sepolia);
        Assert.Equal(originalCreation, sepolia.CreationRequest);
        if (wrong is null)
        {
            var payment = Assert.Single(scenario.Recorder.Payments.Where(p => p.StoreId == scenario.Sepolia.Store.Id));
            Assert.Equal(scenario.Sepolia.Payment.InvoiceId, payment.InvoiceId);
            Assert.Equal("EVM", payment.Details.Network);
            Assert.Equal("84532", payment.Details.ChainId);
            Assert.Equal(FireblocksStoreConfig.BaseSepoliaUsdc, payment.Details.TokenAddress);
            Assert.Equal(FlowAttemptState.Settled, sepolia.State);
        }
        else
        {
            Assert.DoesNotContain(scenario.Recorder.Payments, p => p.StoreId == scenario.Sepolia.Store.Id);
            Assert.Equal(FlowAttemptState.Created, sepolia.State);
            Assert.Null(sepolia.SettlementTransactionId);
            Assert.Null(sepolia.SettlementAmount);
            foreach (var owner in new[] { scenario.Sepolia, scenario.Mainnet })
            {
                Assert.DoesNotContain(owner.Config.ApiCredential, sepolia.Error);
                Assert.DoesNotContain(owner.Config.WebhookSecret, sepolia.Error);
            }
        }
        Assert.Equal(mainnetBefore, await scenario.StoreSnapshot(scenario.Mainnet));
        Assert.Equal(sepoliaBefore, await scenario.StoreSnapshot(scenario.Sepolia));
    }

    private static byte[] Event(Owner owner, string suffix) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
    {
        eventId = owner.Store.Id + suffix,
        eventName = "flow.settlement.updated",
        environmentId = owner.Payment.EnvironmentId,
        data = new { flowId = owner.Payment.FlowId }
    }));

    private static async Task<int> Deliver(Scenario scenario, Owner route, byte[] body, string secret)
    {
        var http = new DefaultHttpContext();
        http.Request.Path = $"/stores/{route.Store.Id}/fireblocks/webhook";
        http.Request.RouteValues["storeId"] = route.Store.Id;
        http.Request.Body = new MemoryStream(body);
        http.Request.ContentLength = body.Length;
        http.Request.Headers["x-dynamic-signature-256"] = "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));
        var controller = new FlowWebhookController(scenario.Webhooks) { ControllerContext = new ControllerContext { HttpContext = http } };
        return Assert.IsAssignableFrom<StatusCodeResult>(await controller.Receive(route.Store.Id, CancellationToken.None)).StatusCode;
    }

    private sealed record Owner(StoreData Store, FireblocksStoreConfig Config, FlowPaymentAttempt Payment, JsonNode Wire);

    private sealed class Scenario(ResetDatabase database, FireblocksPaymentMethodHandler handler) : IAsyncDisposable
    {
        public Owner Sepolia { get; private set; } = null!;
        public Owner Mainnet { get; private set; } = null!;
        public List<string> Reads { get; } = [];
        public Recorder Recorder { get; private set; } = null!;
        public FlowReconciliationService Reconciliation { get; private set; } = null!;
        public FlowWebhookService Webhooks { get; private set; } = null!;
        private Owner[] Owners => [Sepolia, Mainnet];

        public static async Task<Scenario> Create(ResetDatabase database, FireblocksPaymentMethodHandler handler, bool sharedEnvironment)
        {
            var scenario = new Scenario(database, handler);
            scenario.Sepolia = await scenario.Seed(true, sharedEnvironment);
            scenario.Mainnet = await scenario.Seed(false, sharedEnvironment);
            var stores = new StoreRepository(database.Stores, new Newtonsoft.Json.JsonSerializerSettings(), new EventAggregator(new BTCPayServer.Logging.Logs()), null!);
            var configs = new FlowStoreConfigurationProvider(stores, handler);
            var repo = new FlowPaymentAttemptRepository(database);
            scenario.Recorder = new Recorder(scenario.Owners, handler);
            var client = new FlowApiClient(new HttpClient(new ReadHandler(scenario)));
            scenario.Reconciliation = new FlowReconciliationService(repo, configs, client, scenario.Recorder,
                new FakeTimeProvider(Now), NullLogger<FlowReconciliationService>.Instance,
                new FireblocksStoreGuard(database.Stores, database, new HttpContextAccessor()), new FakeReceiptVerifier());
            scenario.Webhooks = new FlowWebhookService(configs, repo, scenario.Reconciliation, new FakeTimeProvider(Now), NullLogger<FlowWebhookService>.Instance);
            await scenario.EditSepoliaDestinationAndEndpoint();
            return scenario;
        }

        private async Task<Owner> Seed(bool testnet, bool sharedEnvironment)
        {
            var id = Guid.NewGuid().ToString("N");
            var config = TestData.Config();
            config.UseBaseSepoliaTestnet = testnet;
            config.ApiEndpoint = "https://provider.fixture.test/api/v0";
            config.EnvironmentId = sharedEnvironment ? "shared-provider-environment" : "environment-" + id;
            config.ApiCredential = "fixture-api-token-" + id;
            config.WebhookSecret = "fixture-webhook-secret-" + id;
            if (testnet) config.SolanaDestinationAddress = "0xABCDEFabcdefABCDEFabcdefABCDEFabcdefABCD";
            var store = new StoreData { Id = id, StoreName = testnet ? "Staging fixture" : "Live fixture", StoreWebsite = "", StoreBlob = "{}", DerivationStrategies = "{}" };
            store.SetPaymentMethodConfig(handler.PaymentMethodId, config.ToStorageToken(handler.Serializer));
            await using (var host = database.Stores.CreateContext())
            {
                host.Stores.Add(store);
                host.StoreSettings.Add(new StoreSettingData { StoreId = id, Name = "Unrelated", Value = JsonSerializer.Serialize(new { keep = id }) });
                await host.SaveChangesAsync();
            }
            var attempt = new FlowPaymentAttempt
            {
                Id = "attempt-" + id, StoreId = id, InvoiceId = "invoice-" + id, AttemptNumber = 1,
                State = FlowAttemptState.Created, CreatedAt = Now, ExpiresAt = Now.AddMinutes(15), RequestedUsd = 2m,
                ApiEndpoint = config.ApiEndpoint, EnvironmentId = config.EnvironmentId, FlowId = "flow-" + id,
                CreationRequest = string.Empty
            };
            var request = FlowPaymentRequestFactory.Create(config, attempt.InvoiceId, attempt.Id, 2m, 900);
            attempt.CreationRequest = JsonSerializer.Serialize(request);
            await new FlowPaymentAttemptRepository(database).AddAsync(attempt);
            var wire = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Dynamic",
                testnet ? "flow-read-base-sepolia.json" : "flow-read.json")))!;
            wire["id"] = attempt.FlowId;
            wire["amount"] = "2";
            wire["memo"] = JsonSerializer.SerializeToNode(request.Memo);
            wire["settlementConfig"] = JsonSerializer.SerializeToNode(request.SettlementConfig);
            wire["destinationConfig"] = JsonSerializer.SerializeToNode(request.DestinationConfig);
            wire["settlementTxHash"] = "fixture-settlement-" + id;
            wire["settlement"]!["amount"] = "2000000";
            wire["settlement"]!["toAddress"] = config.SolanaDestinationAddress;
            return new Owner(store, config, attempt, wire);
        }

        public async Task EditSepoliaDestinationAndEndpoint()
        {
            // Supported same-network settings edits must not rewrite an older
            // attempt's recipient or authenticated server endpoint binding.
            var current = handler.ParsePaymentMethodConfig(Sepolia.Config.ToStorageToken(handler.Serializer));
            current.SolanaDestinationAddress = "0x3333333333333333333333333333333333333333";
            current.ApiEndpoint = "https://updated-sepolia.fixture.test/api/v0";
            await using var host = database.Stores.CreateContext();
            var store = (await host.Stores.FindAsync(Sepolia.Store.Id))!;
            store.SetPaymentMethodConfig(handler.PaymentMethodId, current.ToStorageToken(handler.Serializer));
            await host.SaveChangesAsync();
        }

        public async Task<string> StoreSnapshot(Owner owner)
        {
            await using var host = database.Stores.CreateContext();
            var store = (await host.Stores.AsNoTracking().SingleAsync(s => s.Id == owner.Store.Id));
            Assert.NotNull(store.GetPaymentMethodConfig(handler.PaymentMethodId, onlyEnabled: true));
            var settings = await host.StoreSettings.AsNoTracking().Where(s => s.StoreId == owner.Store.Id).OrderBy(s => s.Name)
                .Select(s => new { s.Name, s.Value }).ToArrayAsync();
            return JsonSerializer.Serialize(new { store.Id, store.StoreName, store.StoreWebsite, store.StoreBlob, store.DerivationStrategies, settings });
        }

        public async Task<FlowPaymentAttempt> Attempt(Owner owner) =>
            (await new FlowPaymentAttemptRepository(database).GetByFlowIdAsync(owner.Store.Id, owner.Payment.FlowId!))!;

        public async ValueTask DisposeAsync()
        {
            var ids = Owners.Select(o => o.Store.Id).ToArray();
            await using var flow = database.CreateDbContext();
            await flow.WebhookEvents.Where(e => ids.Contains(e.StoreId)).ExecuteDeleteAsync();
            await flow.PaymentAttempts.Where(a => ids.Contains(a.StoreId)).ExecuteDeleteAsync();
            await using var host = database.Stores.CreateContext();
            await host.Stores.Where(s => ids.Contains(s.Id)).ExecuteDeleteAsync();
        }

        private sealed class ReadHandler(Scenario scenario) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                var owner = Assert.Single(scenario.Owners.Where(o => request.RequestUri!.AbsolutePath.EndsWith("/flow/" + o.Payment.FlowId, StringComparison.Ordinal)));
                Assert.Equal($"{owner.Payment.ApiEndpoint}/server/{owner.Payment.EnvironmentId}/flow/{owner.Payment.FlowId}", request.RequestUri!.AbsoluteUri);
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                Assert.Equal(owner.Config.ApiCredential, request.Headers.Authorization?.Parameter);
                scenario.Reads.Add(owner.Store.Id);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(owner.Wire.ToJsonString()) });
            }
        }
    }

    private sealed class Recorder(Owner[] owners, FireblocksPaymentMethodHandler handler) : IFlowPaymentRecorder
    {
        public List<(string StoreId, string InvoiceId, FireblocksPaymentDetails Details)> Payments { get; } = [];
        public Task<FlowPaymentRecordResult> RecordAsync(FlowPaymentAttempt attempt, FlowSettlementEvidence evidence, SolanaReceiptProof? proof, CancellationToken cancellationToken = default)
        {
            var owner = Assert.Single(owners.Where(o => o.Payment.Id == attempt.Id));
            Assert.Equal(owner.Store.Id, attempt.StoreId);
            Assert.Equal(owner.Payment.InvoiceId, attempt.InvoiceId);
            var invoice = new InvoiceEntity { Id = attempt.InvoiceId, StoreId = attempt.StoreId, Currency = "USD", Price = 2m };
            var data = BtcPayFlowPaymentRecorder.CreatePaymentData(invoice, attempt, evidence, handler, proof);
            Assert.Equal(owner.Payment.InvoiceId, data.InvoiceDataId);
            var details = data.GetBlob().GetDetails<FireblocksPaymentDetails>(handler);
            Assert.Equal(owner.Config.SolanaDestinationAddress, details.Destination);
            Payments.Add((attempt.StoreId, attempt.InvoiceId, details));
            return Task.FromResult(FlowPaymentRecordResult.Recorded);
        }
    }
}
