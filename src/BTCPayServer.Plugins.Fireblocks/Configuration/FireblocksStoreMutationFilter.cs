using BTCPayServer.Services.Stores;
using BTCPayServer.Plugins.Fireblocks.Controllers;
using BTCPayServer.Controllers.Greenfield;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace BTCPayServer.Plugins.Fireblocks.Configuration;

// Authorization runs first. Refresh its authorized store under the lease so stale
// request snapshots cannot restore setup that a concurrent reset already destroyed.
// Host UpdateStore copies the whole row even for unrelated settings. Those mutations
// need shared admission, but must not queue behind another shared Flow creation.
public sealed class FireblocksStoreMutationFilter(IFireblocksStoreGuard guard, StoreRepository stores) : IAsyncActionFilter
{
    internal const string LeaseKey = "Fireblocks.StoreMutationLease";
    internal sealed record LeaseState(string StoreId, bool Exclusive);

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        var store = http.GetStoreDataOrNull();
        var isFireblocksController = context.Controller is UIFireblocksController;
        var isFireblocksPaymentMethod = context.Controller is GreenfieldStorePaymentMethodsController &&
            string.Equals(context.RouteData.Values["paymentMethodId"]?.ToString(), "FIREBLOCKS-FLOW", StringComparison.OrdinalIgnoreCase);
        // Wallet actions never write the host store row. The wallet service
        // acquires exclusive admission for its local writes after remote proof.
        if (store is null || context.Controller is UIFireblocksWalletController or UIFireblocksSweepController ||
            HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method))
        {
            await next();
            return;
        }
        var exclusive = isFireblocksController || isFireblocksPaymentMethod;
        await using var lease = await guard.LockAsync(store.Id, http.RequestAborted, exclusive);
        http.Items[LeaseKey] = new LeaseState(store.Id, exclusive);
        try
        {
            var fresh = await stores.FindStore(store.Id);
            if (fresh is null) { context.Result = new NotFoundResult(); return; }
            // FindStore(id) reloads scalars but not authorization-path navigation
            // metadata, which the host includes in StoreEvent.Updated notifications.
            fresh.UserStores = store.UserStores;
            http.SetStoreData(fresh);
            if (isFireblocksPaymentMethod && HttpMethods.IsDelete(http.Request.Method))
            {
                context.Result = new BadRequestObjectResult("Disable checkout instead. To clear Fireblocks setup use the explicitly confirmed reset in store settings.");
                return;
            }
            await next();
        }
        finally { http.Items.Remove(LeaseKey); }
    }
}
