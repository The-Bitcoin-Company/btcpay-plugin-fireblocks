using BTCPayServer;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Controllers;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using BTCPayServer.Plugins.Fireblocks.Payments;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public class FlowConfigurationTests
{
    private const string Address = "11111111111111111111111111111111";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddressOnlyCheckoutAndDestinationEditPreserveSecretsAndHistory(bool upgrade)
    {
        using var services = new ServiceCollection().AddLogging().AddControllers().Services.BuildServiceProvider();
        var handler = new FireblocksPaymentMethodHandler(null!);
        var store = new StoreData { Id = "store" };
        var config = TestData.Config();
        config.SolanaDestinationAddress = Address;
        if (upgrade) store.SetPaymentMethodConfig(handler.PaymentMethodId, config.ToStorageToken(handler.Serializer));
        var context = new DefaultHttpContext { RequestServices = services };
        context.SetStoreData(store);
        var writer = new Writer();
        var controller = new UIFireblocksController(writer, handler, new ConfigurationBuilder().Build())
        {
            ControllerContext = new ControllerContext { HttpContext = context, RouteData = new() },
            TempData = new TempDataDictionary(context, new TempProvider())
        };
        var posted = new FireblocksStoreConfigViewModel
        {
            Enabled = true, EnvironmentId = config.EnvironmentId, ApiEndpoint = config.ApiEndpoint,
            ApiCredential = upgrade ? null : config.ApiCredential,
            WebhookSecret = upgrade ? null : config.WebhookSecret,
            HostedPaymentBaseUrl = config.HostedPaymentBaseUrl, SolanaDestinationAddress = Address
        };
        // An already-saved address (including one copied from a legacy vault) is not replaced on load/save.
        if (upgrade)
        {
            var view = Assert.IsType<ViewResult>(await controller.Configure());
            Assert.Equal(Address, Assert.IsType<FireblocksStoreConfigViewModel>(view.Model).SolanaDestinationAddress);
        }
        controller.TryValidateModel(posted);
        Assert.IsType<RedirectToActionResult>(await controller.Configure(posted));
        Assert.Equal(1, writer.Writes);
        var saved = handler.ParsePaymentMethodConfig(store.GetPaymentMethodConfig(handler.PaymentMethodId, onlyEnabled: true)!);
        Assert.Equal(Address, saved.SolanaDestinationAddress);
        Assert.Equal(config.ApiCredential, saved.ApiCredential);
        Assert.Equal(config.WebhookSecret, saved.WebhookSecret);

        var factory = TestDbContextFactory.Create();
        using var connection = factory.OwnedConnection;
        var attempts = new FlowPaymentAttemptRepository(factory);
        var provider = new FakeFlowApiClient();
        provider.Returns(new FlowPaymentLink("flow-a", "https://pay.dynamic.test/a", null));
        provider.Returns(new FlowPaymentLink("flow-b", "https://pay.dynamic.test/b", null));
        var now = new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);
        var payments = new FlowPaymentService(attempts, provider, new FakeTimeProvider(now), receiptVerifier: new FakeReceiptVerifier());
        var old = await payments.CreateOrGetPaymentLinkAsync("store", "invoice-a", 25m, now.AddMinutes(15), saved);
        old.SettlementTransactionId = "settlement-a";
        old.SettlementAmount = 25m;
        old.SettlementAmountAtomic = "25000000";
        old.SettlementCompletedAt = now;
        Assert.True(await attempts.ReserveSettlementAsync(old, FakeReceiptVerifier.ReservationProof(old)));
        old.State = FlowAttemptState.Settled;
        await attempts.FinalizeSettlementAsync(old);

        posted.ApiCredential = null;
        posted.WebhookSecret = null;
        posted.SolanaDestinationAddress = "So11111111111111111111111111111111111111112";
        controller.TryValidateModel(posted);
        Assert.IsType<RedirectToActionResult>(await controller.Configure(posted));
        saved = handler.ParsePaymentMethodConfig(store.GetPaymentMethodConfig(handler.PaymentMethodId)!);
        var viewAfter = Assert.IsType<ViewResult>(await controller.Configure());
        var model = Assert.IsType<FireblocksStoreConfigViewModel>(viewAfter.Model);
        Assert.Equal(posted.SolanaDestinationAddress, model.SolanaDestinationAddress);
        Assert.True(string.IsNullOrEmpty(model.ApiCredential));
        Assert.True(string.IsNullOrEmpty(model.WebhookSecret));
        Assert.Equal(config.ApiCredential, saved.ApiCredential);
        Assert.Equal(config.WebhookSecret, saved.WebhookSecret);
        var created = await payments.CreateOrGetPaymentLinkAsync("store", "invoice-b", 25m, now.AddMinutes(15), saved);
        var history = (await attempts.GetLatestAsync("store", "invoice-a"))!;
        Assert.Equal(old.CreationRequest, history.CreationRequest);
        Assert.Equal(FlowAttemptState.Settled, history.State);
        Assert.Equal(old.SettlementTransactionId, history.SettlementTransactionId);
        Assert.Equal(old.SettlementAmount, history.SettlementAmount);
        Assert.Equal(old.SettlementAmountAtomic, history.SettlementAmountAtomic);
        Assert.Equal(old.SettlementCompletedAt, history.SettlementCompletedAt);
        Assert.Equal(Address, Destination(history));
        Assert.Equal(posted.SolanaDestinationAddress, Destination(created));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UiNetworkEditAndCancelLeaveConfiguredSetupIntact(bool initial)
    {
        var handler = new FireblocksPaymentMethodHandler(null!);
        var config = TestData.Config();
        config.UseBaseSepoliaTestnet = initial;
        if (initial) config.SolanaDestinationAddress = "0x1111111111111111111111111111111111111111";
        var store = new StoreData { Id = "store" };
        store.SetPaymentMethodConfig(handler.PaymentMethodId, config.ToStorageToken(handler.Serializer));
        var original = store.GetPaymentMethodConfig(handler.PaymentMethodId)!.ToString();
        var http = new DefaultHttpContext();
        http.SetStoreData(store);
        var writer = new Writer();
        var controller = new UIFireblocksController(writer, handler, new ConfigurationBuilder().Build())
        {
            ControllerContext = new ControllerContext { HttpContext = http, RouteData = new() }
        };
        var model = new FireblocksStoreConfigViewModel
        {
            Enabled = true, UseBaseSepoliaTestnet = !initial, EnvironmentId = config.EnvironmentId,
            ApiEndpoint = config.ApiEndpoint, HostedPaymentBaseUrl = config.HostedPaymentBaseUrl,
            SolanaDestinationAddress = initial ? Address : "0x1111111111111111111111111111111111111111"
        };
        Assert.IsType<ViewResult>(await controller.Configure(model));
        Assert.False(controller.ModelState.IsValid);
        Assert.Equal(0, writer.Writes);
        Assert.Equal(original, store.GetPaymentMethodConfig(handler.PaymentMethodId)!.ToString());
        // Cancel navigates to this read-only GET, which shows only the saved network.
        var cancelled = Assert.IsType<ViewResult>(await controller.Configure());
        Assert.Equal(initial, Assert.IsType<FireblocksStoreConfigViewModel>(cancelled.Model).UseBaseSepoliaTestnet);
        Assert.Equal(original, store.GetPaymentMethodConfig(handler.PaymentMethodId)!.ToString());
    }

    [Fact]
    public void RuntimeContainsNoCoreVaultOrLegacySweepTypesOrRoutes()
    {
        var types = typeof(Plugin).Assembly.GetTypes();
        Assert.DoesNotContain(types, t => t.Namespace == "BTCPayServer.Plugins.Fireblocks.Core" ||
            t.Name.Contains("Vault") || t.Name.Contains("CoreApi") || t.Name.Contains("SweepWorker"));
        Assert.DoesNotContain(typeof(UIFireblocksController).GetMethods(), m =>
            m.Name is "ConfigureCore" or "ConfigureVault" or "Sweep");
    }

    private static string? Destination(FlowPaymentAttempt attempt) =>
        (string?)JObject.Parse(attempt.CreationRequest)["destinationConfig"]?["destinations"]?[0]?["identifier"];

    private sealed class Writer : IStoreConfigurationWriter
    {
        public int Writes;
        public Task Update(StoreData store) { Writes++; return Task.CompletedTask; }
    }
    private sealed class TempProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
