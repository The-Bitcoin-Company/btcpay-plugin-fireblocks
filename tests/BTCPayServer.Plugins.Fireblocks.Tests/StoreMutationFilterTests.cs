using BTCPayServer;
using BTCPayServer.Controllers.Greenfield;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Payments;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public sealed class StoreMutationFilterTests(ResetDatabase database) : IClassFixture<ResetDatabase>
{
    private static ActionExecutingContext Context(object controller, string method, string paymentMethod, StoreData store)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.SetStoreData(store);
        var route = new RouteData();
        route.Values["storeId"] = store.Id;
        route.Values["paymentMethodId"] = paymentMethod;
        return new ActionExecutingContext(new ActionContext(http, route, new ActionDescriptor()), [], new Dictionary<string, object?>(), controller);
    }
    private static ActionExecutionDelegate Next(ActionExecutingContext context, Action action) => () =>
    {
        action();
        return Task.FromResult(new ActionExecutedContext(context, [], context.Controller));
    };
    private StoreRepository Stores() => new(database.Stores, new JsonSerializerSettings(), new EventAggregator(new BTCPayServer.Logging.Logs()), null!);
    private FireblocksStoreGuard Guard() => new(database.Stores, database, new HttpContextAccessor());
    private FireblocksStoreMutationFilter Filter() => new(Guard(), Stores());
    private async Task<StoreData> Seed()
    {
        var handler = new FireblocksPaymentMethodHandler(null!);
        var store = new StoreData { Id = Guid.NewGuid().ToString("N"), StoreName = "fixture", StoreWebsite = "", StoreBlob = "{}", DerivationStrategies = "{}" };
        store.SetPaymentMethodConfig(handler.PaymentMethodId, TestData.Config().ToStorageToken(handler.Serializer));
        await using var db = database.Stores.CreateContext();
        db.Stores.Add(store);
        await db.SaveChangesAsync();
        return store;
    }

    [Fact]
    public void FilterIsRegisteredInMvc()
    {
        var services = new ServiceCollection();
        services.AddFireblocksPaymentMethod();
        using var provider = services.BuildServiceProvider();
        Assert.Contains(provider.GetRequiredService<IOptions<MvcOptions>>().Value.Filters,
            filter => filter is ServiceFilterAttribute service && service.ServiceType == typeof(FireblocksStoreMutationFilter));
    }

    [Fact]
    public async Task FireblocksGreenfieldDeleteIsDeniedWithoutCallingHostAction()
    {
        var store = await Seed();
        var context = Context(new GreenfieldStorePaymentMethodsController(null!, null!, null!, null!), "DELETE", "FIREBLOCKS-FLOW", store);
        await Filter().OnActionExecutionAsync(context, Next(context, () => throw new InvalidOperationException("Delete must not execute")));
        Assert.IsType<BadRequestObjectResult>(context.Result);
        await using var db = database.Stores.CreateContext();
        Assert.NotNull((await db.Stores.FindAsync(store.Id))!.GetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod));
    }

    [Fact]
    public async Task FireblocksPutRefreshesStaleStoreAfterReset()
    {
        var stale = await Seed();
        await new FireblocksStoreGuard(database.Stores, database, new HttpContextAccessor()).ResetAsync(stale.Id, true, true);
        var context = Context(new GreenfieldStorePaymentMethodsController(null!, null!, null!, null!), "PUT", "FIREBLOCKS-FLOW", stale);
        var called = false;
        await Filter().OnActionExecutionAsync(context, Next(context, () =>
        {
            called = true;
            var token = context.HttpContext.GetStoreData().GetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod)!;
            var fresh = FireblocksStoreConfig.Parse(token, JsonSerializer.CreateDefault());
            Assert.True(fresh.UseBaseSepoliaTestnet);
            Assert.Empty(fresh.ApiCredential);
            Assert.NotEmpty(fresh.SetupId);
        }));
        Assert.True(called);
    }

    [Fact]
    public async Task ReadOnlyHostRequestsAreNotLockedOrReloaded()
    {
        var store = new StoreData { Id = "unrelated" };
        var context = Context(new object(), "GET", "BTC-CHAIN", store);
        var called = false;
        await new FireblocksStoreMutationFilter(null!, null!).OnActionExecutionAsync(context, Next(context, () => called = true));
        Assert.True(called);
        Assert.Same(store, context.HttpContext.GetStoreData());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleUnrelatedFullRowWriteCannotRestoreResetSecrets(bool genericPaymentMethod)
    {
        var stale = await Seed();
        await Guard().ResetAsync(stale.Id, true, true);
        var controller = genericPaymentMethod ? (object)new GreenfieldStorePaymentMethodsController(null!, null!, null!, null!) : new object();
        var context = Context(controller, "PUT", "BTC-CHAIN", stale);
        await Filter().OnActionExecutionAsync(context, async () =>
        {
            var refreshed = context.HttpContext.GetStoreData();
            refreshed.StoreName = "unrelated update";
            // The real host method overwrites every scalar, including Fireblocks token and checkout exclusion.
            await Stores().UpdateStore(refreshed);
            return new ActionExecutedContext(context, [], controller);
        });
        var saved = (await Stores().FindStore(stale.Id))!;
        var config = FireblocksStoreConfig.Parse(saved.GetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod)!, JsonSerializer.CreateDefault());
        Assert.True(config.UseBaseSepoliaTestnet);
        Assert.NotEmpty(config.SetupId);
        Assert.Empty(config.ApiCredential);
        Assert.Empty(config.WebhookSecret);
        Assert.Empty(config.SolanaDestinationAddress);
        Assert.Null(saved.GetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod, onlyEnabled: true));
        Assert.Equal("unrelated update", saved.StoreName);
    }

    [Fact]
    public async Task UnrelatedWriteDoesNotWaitBehindSharedFlowCreationAdmission()
    {
        var store = await Seed();
        await using var creationLease = await Guard().LockAsync(store.Id);
        var context = Context(new object(), "PUT", "BTC-CHAIN", store);
        await Filter().OnActionExecutionAsync(context, async () =>
        {
            context.HttpContext.GetStoreData().StoreName = "concurrent update";
            await Stores().UpdateStore(context.HttpContext.GetStoreData());
            return new ActionExecutedContext(context, [], context.Controller);
        }).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("concurrent update", (await Stores().FindStore(store.Id))!.StoreName);
    }

    [Fact]
    public async Task ResetWaitsForAdmittedHostWriteAndPreservesItsUnrelatedChange()
    {
        var store = await Seed();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = Context(new object(), "PUT", "BTC-CHAIN", store);
        var update = Filter().OnActionExecutionAsync(context, async () =>
        {
            entered.SetResult();
            await finish.Task;
            context.HttpContext.GetStoreData().StoreName = "before reset";
            await Stores().UpdateStore(context.HttpContext.GetStoreData());
            return new ActionExecutedContext(context, [], context.Controller);
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reset = Guard().ResetAsync(store.Id, true, true);
        try
        {
            await Task.Delay(100);
            Assert.False(reset.IsCompleted);
        }
        finally { finish.SetResult(); }
        await update;
        await reset;
        var saved = (await Stores().FindStore(store.Id))!;
        Assert.Equal("before reset", saved.StoreName);
        var config = FireblocksStoreConfig.Parse(saved.GetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod)!, JsonSerializer.CreateDefault());
        Assert.True(config.UseBaseSepoliaTestnet);
        Assert.Empty(config.ApiCredential);
        Assert.Null(saved.GetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod, onlyEnabled: true));
    }
}
