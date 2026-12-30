using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Plugins.Fireblocks.Flow;
using BTCPayServer.Plugins.Webhooks;
using BTCPayServer.Plugins.Webhooks.HostedServices;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;
using WebhookDeliveryStatus = BTCPayServer.Client.Models.WebhookDeliveryStatus;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

// Use the host's actual migrations, not EnsureCreated: the pinned EF model
// declares one-to-one indexes for native webhook history whereas production
// migrations correctly allow multiple subscriptions and deliveries per invoice.
public sealed class ReceiptWebhookDatabase : IDisposable
{
    public ResetDatabase Database { get; } = new(migrateHost: true);
    public void Dispose() => Database.Dispose();
}

public sealed class ReceiptWebhookPipelineTests(ReceiptWebhookDatabase fixture) : IClassFixture<ReceiptWebhookDatabase>
{
    private ResetDatabase Database => fixture.Database;
    [Fact]
    public async Task NativeTriggerFiltersStoresAndSubscriptionsAndSignsSafeExactPayload()
    {
        await using var harness = await ReceiptWebhookHarness.Create(Database);
        var subscribed = await harness.Subscribe(harness.StoreId);
        await harness.Subscribe(harness.StoreId, "InvoiceSettled");
        await harness.Subscribe(harness.StoreId, active: false);
        var otherStore = await harness.AddStore();
        await harness.Subscribe(otherStore);
        var invoiceEvents = new List<string>();
        using var sub = harness.Events.Subscribe<InvoiceEvent>(e => invoiceEvents.Add(e.Name));
        harness.Publish(new("attempt-fixture", "held", "OverpaymentReview", ReceiptFixture.Now, 9,
            "18446744073709551615", "0", ReceiptFixture.Now.AddMinutes(15)));
        await harness.Provider.WaitForPendingEventsAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var request = await harness.Read();
        ReceiptWebhookHarness.AssertSignature(request);
        var json = JObject.Parse(request.Body);
        Assert.Equal(subscribed, json.Value<string>("webhookId")); Assert.Equal(harness.StoreId, json.Value<string>("storeId"));
        Assert.Equal(harness.InvoiceId, json.Value<string>("invoiceId")); Assert.Equal(1, json.Value<int>("schemaVersion"));
        Assert.Equal(FlowReceiptWebhookEvent.EventType, json.Value<string>("type"));
        Assert.Equal("18446744073709551615", json["receipt"]!["reportedAmountAtomic"]!.Value<string>());
        Assert.Equal(JTokenType.String, json["receipt"]!["reportedAmountAtomic"]!.Type);
        Assert.Equal("0", json["receipt"]!["verifiedAmountAtomic"]!.Value<string>());
        Assert.Equal(new[] { "attemptId", "state", "reason", "observedAt", "revision", "reportedAmountAtomic", "verifiedAmountAtomic", "retryAt" }.Order(),
            ((JObject)json["receipt"]!).Properties().Select(p => p.Name).Order());
        Assert.Equal(new[] { "deliveryId", "webhookId", "originalDeliveryId", "isRedelivery", "type", "timestamp", "storeId", "schemaVersion", "invoiceId", "receipt" }.Order(),
            json.Properties().Select(p => p.Name).Order());
        Assert.False(json.Value<bool>("isRedelivery"));
        Assert.Equal(json.Value<string>("deliveryId"), json.Value<string>("originalDeliveryId"));
        var delivery = await harness.WaitForHistory(subscribed, json.Value<string>("deliveryId")!);
        Assert.Equal(WebhookDeliveryStatus.HttpSuccess, delivery.GetBlob()!.Status);
        Assert.Empty(invoiceEvents); Assert.False(harness.Requests.TryRead(out _));
        await using var host = Database.Stores.CreateContext();
        Assert.False(await host.Payments.AnyAsync(p => p.InvoiceDataId == harness.InvoiceId));
    }

    [Fact]
    public async Task UnsubscribedStoreProducesNoOutboundRequest()
    {
        await using var harness = await ReceiptWebhookHarness.Create(Database);
        await harness.Subscribe(await harness.AddStore());
        harness.Publish(new("attempt-fixture", "pending", "AwaitingProvider", ReceiptFixture.Now, 0, null, null, null));
        await harness.Provider.WaitForPendingEventsAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(harness.Requests.TryRead(out _));
    }

    [Fact]
    public async Task NativeFailureRetryAndManualRedeliveryPreserveLogicalIdentityAndNulls()
    {
        await using var harness = await ReceiptWebhookHarness.Create(Database, failFirst: true);
        var webhook = await harness.Subscribe(harness.StoreId, automaticRedelivery: true);
        harness.Publish(new("attempt-fixture", "pending", "NotFinalized", ReceiptFixture.Now, 2, "25000000", null, ReceiptFixture.Now.AddMinutes(1)));
        var first = await harness.Read(); ReceiptWebhookHarness.AssertSignature(first);
        var original = JObject.Parse(first.Body);
        Assert.Equal(JTokenType.Null, original["receipt"]!["verifiedAmountAtomic"]!.Type);
        var failed = await harness.WaitForHistory(webhook, original.Value<string>("deliveryId")!);
        Assert.Equal(WebhookDeliveryStatus.HttpError, failed.GetBlob()!.Status);
        var retry = await harness.Read(TimeSpan.FromSeconds(20)); ReceiptWebhookHarness.AssertSignature(retry);
        var retried = JObject.Parse(retry.Body);
        Assert.True(retried.Value<bool>("isRedelivery"));
        Assert.Equal(original.Value<string>("deliveryId"), retried.Value<string>("originalDeliveryId"));
        Assert.True(JToken.DeepEquals(original["receipt"], retried["receipt"]));
        await harness.WaitForHistory(webhook, retried.Value<string>("deliveryId")!);
        var manualId = await harness.Sender.Redeliver(retried.Value<string>("deliveryId")!);
        var manual = await harness.Read(); ReceiptWebhookHarness.AssertSignature(manual);
        var redelivered = JObject.Parse(manual.Body);
        Assert.Equal(manualId, redelivered.Value<string>("deliveryId"));
        Assert.NotEqual(retried.Value<string>("deliveryId"), redelivered.Value<string>("deliveryId"));
        Assert.Equal(original.Value<string>("deliveryId"), redelivered.Value<string>("originalDeliveryId"));
        Assert.True(JToken.DeepEquals(original["receipt"], redelivered["receipt"]));
        await harness.WaitForHistory(webhook, manualId!);
    }
}

// Real native provider/sender/history, but the only outbound transport is an
// in-memory HTTP fixture. Never contact an external service or use real secrets.
internal sealed class ReceiptWebhookHarness : IAsyncDisposable
{
    public const string Secret = "synthetic-native-webhook-secret";
    private readonly ResetDatabase database;
    private readonly HttpClient client;
    public string StoreId { get; private set; } = "";
    public string InvoiceId { get; private set; } = "";
    public EventAggregator Events { get; }
    private readonly bool ownsEvents;
    public StoreRepository Stores { get; }
    public WebhookSender Sender { get; }
    public WebhookProviderHostedService Provider { get; }
    public ChannelReader<CapturedRequest> Requests { get; }

    private ReceiptWebhookHarness(ResetDatabase database, bool failFirst, EventAggregator? events = null)
    {
        this.database = database;
        Events = events ?? new EventAggregator(new BTCPayServer.Logging.Logs()); ownsEvents = events is null;
        var requests = Channel.CreateUnbounded<CapturedRequest>(); Requests = requests.Reader;
        client = new HttpClient(new Receiver(requests.Writer, failFirst));
        Stores = new StoreRepository(database.Stores, new JsonSerializerSettings(), Events, null!);
        Sender = new WebhookSender(Stores, new ClientFactory(client), database.Stores, NullLogger<WebhookSender>.Instance);
        Provider = new WebhookProviderHostedService(Events, database.Stores, [new FlowReceiptWebhookProvider()], Sender,
            NullLogger<WebhookProviderHostedService>.Instance);
    }

    public static async Task<ReceiptWebhookHarness> Create(ResetDatabase database, bool failFirst = false)
    {
        var h = new ReceiptWebhookHarness(database, failFirst);
        h.StoreId = await h.AddStore(); h.InvoiceId = "i-" + Guid.NewGuid().ToString("N");
        await using var host = database.Stores.CreateContext();
        var row = new InvoiceData { Id = h.InvoiceId, StoreDataId = h.StoreId, Status = "New" };
        row.SetBlob(new InvoiceEntity { Id = h.InvoiceId, StoreId = h.StoreId, Currency = "USD", Price = 25m,
            Version = InvoiceEntity.Lastest_Version });
        host.Invoices.Add(row); await host.SaveChangesAsync();
        await h.Sender.StartAsync(default); await h.Provider.StartAsync(default);
        return h;
    }

    public static async Task<ReceiptWebhookHarness> ForInvoice(ResetDatabase database, string storeId, string invoiceId, EventAggregator? events = null)
    {
        var h = new ReceiptWebhookHarness(database, false, events: events) { StoreId = storeId, InvoiceId = invoiceId };
        await h.Sender.StartAsync(default); await h.Provider.StartAsync(default);
        return h;
    }

    public async Task<string> AddStore()
    {
        var id = "s-" + Guid.NewGuid().ToString("N");
        await using var host = database.Stores.CreateContext();
        host.Stores.Add(new StoreData { Id = id, StoreName = "synthetic", StoreWebsite = "", StoreBlob = "{}", DerivationStrategies = "{}" });
        await host.SaveChangesAsync(); return id;
    }

    public Task<string> Subscribe(string store, string type = FlowReceiptWebhookEvent.EventType, bool active = true, bool automaticRedelivery = false, bool everything = false) =>
        Stores.CreateWebhook(store, new WebhookBlob { Url = "https://receiver.test/synthetic", Secret = Secret, Active = active,
            AutomaticRedelivery = automaticRedelivery, AuthorizedEvents = new AuthorizedWebhookEvents { Everything = everything, SpecificEvents = [type] } });
    public void Publish(FlowReceiptVerificationResult receipt) => Events.Publish(new FlowReceiptVerificationChanged(StoreId, InvoiceId, receipt));
    public async Task<CapturedRequest> Read(TimeSpan? timeout = null) => await Requests.ReadAsync().AsTask().WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
    public async Task<WebhookDeliveryData> WaitForHistory(string webhookId, string deliveryId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var delivery = await Stores.GetWebhookDelivery(StoreId, webhookId, deliveryId);
            if (delivery is not null) return delivery;
            await Task.Delay(20, timeout.Token);
        }
    }
    public static void AssertSignature(CapturedRequest request) => Assert.Equal("sha256=" +
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(request.Body))).ToLowerInvariant(), request.Signature);
    public async ValueTask DisposeAsync()
    {
        await Provider.StopAsync(default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Sender.StopAsync(timeout.Token);
        client.Dispose(); if (ownsEvents) Events.Dispose();
    }
    internal sealed record CapturedRequest(string Body, string Signature);
    private sealed class ClientFactory(HttpClient client) : IHttpClientFactory
    { public HttpClient CreateClient(string name) => client; }
    private sealed class Receiver(ChannelWriter<CapturedRequest> requests, bool failFirst) : HttpMessageHandler
    {
        private int count;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            await requests.WriteAsync(new(body, request.Content.Headers.GetValues("BTCPay-Sig").Single()), ct);
            return new HttpResponseMessage(failFirst && Interlocked.Increment(ref count) == 1 ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);
        }
    }
}
