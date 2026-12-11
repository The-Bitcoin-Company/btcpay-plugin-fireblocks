using BTCPayServer;
using BTCPayServer.Abstractions.Constants;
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
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public sealed class ResetNetworkControllerTests(ResetDatabase database) : IClassFixture<ResetDatabase>
{
    private readonly FireblocksPaymentMethodHandler handler = new(null!);

    private async Task<StoreData> Seed(bool testnet)
    {
        var config = TestData.Config();
        config.UseBaseSepoliaTestnet = testnet;
        if (testnet) config.SolanaDestinationAddress = "0x1111111111111111111111111111111111111111";
        var store = new StoreData { Id = Guid.NewGuid().ToString("N"), StoreName = "fixture", StoreWebsite = "", DerivationStrategies = "{}", StoreBlob = "{}" };
        store.SetPaymentMethodConfig(handler.PaymentMethodId, config.ToStorageToken(handler.Serializer));
        await using var db = database.Stores.CreateContext();
        db.Stores.Add(store);
        await db.SaveChangesAsync();
        return store;
    }

    private UIFireblocksController Controller(StoreData store)
    {
        var http = new DefaultHttpContext();
        http.SetStoreData(store);
        return new UIFireblocksController(null!, handler, new ConfigurationBuilder().Build(),
            new FireblocksStoreGuard(database.Stores, database, new HttpContextAccessor()))
        {
            ControllerContext = new ControllerContext { HttpContext = http, RouteData = new() },
            TempData = new TempDataDictionary(http, new TempProvider())
        };
    }

    private async Task Attempt(StoreData store, FlowAttemptState state)
    {
        await using var db = database.CreateDbContext();
        db.PaymentAttempts.Add(new FlowPaymentAttempt
        {
            Id = Guid.NewGuid().ToString("N"), StoreId = store.Id, InvoiceId = Guid.NewGuid().ToString("N"),
            State = state, AttemptNumber = 1, CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(-1), RequestedUsd = 1m,
            ApiEndpoint = "https://api.dynamic.test", EnvironmentId = "fixture", CreationRequest = "{}"
        });
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedResetPersistsTargetAndShowsSuccessDespiteOtherStoreOutstandingAttempt(bool initial)
    {
        var store = await Seed(initial);
        var other = await Seed(initial);
        await Attempt(other, FlowAttemptState.Created);
        await Attempt(store, FlowAttemptState.Settled);
        await Attempt(store, FlowAttemptState.Cancelled);
        await Attempt(store, FlowAttemptState.Failed);
        var controller = Controller(store);
        var redirect = Assert.IsType<RedirectToActionResult>(await controller.ResetNetwork(!initial, true));
        Assert.Equal(nameof(UIFireblocksController.Configure), redirect.ActionName);
        Assert.Equal(store.Id, redirect.RouteValues!["storeId"]);
        Assert.Contains("reset", Assert.IsType<string>(controller.TempData[WellKnownTempData.SuccessMessage]));
        await using var db = database.Stores.CreateContext();
        var fresh = (await db.Stores.FindAsync(store.Id))!;
        var view = Assert.IsType<ViewResult>(await Controller(fresh).Configure());
        var model = Assert.IsType<FireblocksStoreConfigViewModel>(view.Model);
        Assert.Equal(!initial, model.UseBaseSepoliaTestnet);
        Assert.Equal(!initial, model.SavedTestnet);
        Assert.False(model.Enabled);
        Assert.False(model.HasApiCredential);
        Assert.False(model.HasWebhookSecret);
        Assert.Empty(model.SolanaDestinationAddress);
        var untouched = (await db.Stores.FindAsync(other.Id))!;
        Assert.True(JToken.DeepEquals(other.GetPaymentMethodConfig(handler.PaymentMethodId), untouched.GetPaymentMethodConfig(handler.PaymentMethodId)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DeniedResetRendersErrorLocallyWithoutLeakingTempDataOrChangingSetup(bool initial, bool confirmed)
    {
        var store = await Seed(initial);
        // Even an expired attempt may still settle at the provider. Do not silently discard it.
        await Attempt(store, FlowAttemptState.Created);
        var original = store.GetPaymentMethodConfig(handler.PaymentMethodId)!.DeepClone();
        var controller = Controller(store);
        // MVC model binding records this value using the reset form's lowercase
        // field name. Checkbox tag helpers otherwise prefer it to the saved model.
        controller.ModelState.SetModelValue("useBaseSepoliaTestnet", (!initial).ToString(), (!initial).ToString());
        var view = Assert.IsType<ViewResult>(await controller.ResetNetwork(!initial, confirmed));
        Assert.Equal("/Views/UIFireblocks/Configure.cshtml", view.ViewName);
        var model = Assert.IsType<FireblocksStoreConfigViewModel>(view.Model);
        Assert.Equal(initial, model.UseBaseSepoliaTestnet);
        Assert.False(controller.ModelState.ContainsKey(nameof(model.UseBaseSepoliaTestnet)));
        Assert.True(model.HasApiCredential);
        Assert.Empty(model.ApiCredential!);
        Assert.Empty(model.WebhookSecret!);
        Assert.False(controller.ModelState.IsValid);
        var error = Assert.Single(controller.ModelState[string.Empty]!.Errors);
        Assert.Contains(confirmed ? "unresolved Flow attempts" : "Confirm loss", error.ErrorMessage);
        Assert.Empty(controller.TempData);
        await using var db = database.Stores.CreateContext();
        var fresh = (await db.Stores.FindAsync(store.Id))!;
        Assert.True(JToken.DeepEquals(original, fresh.GetPaymentMethodConfig(handler.PaymentMethodId)));
    }

    private sealed class TempProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
