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
    private FireblocksStoreMutationFilter Filter()
    {
        var stores = new StoreRepository(database.Stores, new JsonSerializerSettings(), null!, null!);
        return new FireblocksStoreMutationFilter(new FireblocksStoreGuard(database.Stores, database, new HttpContextAccessor()), stores);
    }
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrelatedMutationsAreNotLockedOrReloaded(bool genericPaymentMethod)
    {
        var store = new StoreData { Id = "unrelated" };
        var controller = genericPaymentMethod ? (object)new GreenfieldStorePaymentMethodsController(null!, null!, null!, null!) : new object();
        var context = Context(controller, "PUT", "BTC-CHAIN", store);
        var called = false;
        await new FireblocksStoreMutationFilter(null!, null!).OnActionExecutionAsync(context, Next(context, () => called = true));
        Assert.True(called);
        Assert.Same(store, context.HttpContext.GetStoreData());
    }
}
