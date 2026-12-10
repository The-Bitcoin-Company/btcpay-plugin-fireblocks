using BTCPayServer.Services.Stores;
using BTCPayServer.Plugins.Fireblocks.Controllers;
using BTCPayServer.Controllers.Greenfield;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace BTCPayServer.Plugins.Fireblocks.Configuration;

// Authorization runs first. Refresh its authorized store under the lease so stale
// request snapshots cannot restore setup that a concurrent reset already destroyed.
public sealed class FireblocksStoreMutationFilter(IFireblocksStoreGuard guard, StoreRepository stores) : IAsyncActionFilter
{
    internal const string LeaseKey = "Fireblocks.StoreMutationLease";

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        var store = http.GetStoreDataOrNull();
        var isFireblocksController = context.Controller is UIFireblocksController;
        var isFireblocksPaymentMethod = context.Controller is GreenfieldStorePaymentMethodsController &&
            string.Equals(context.RouteData.Values["paymentMethodId"]?.ToString(), "FIREBLOCKS-FLOW", StringComparison.OrdinalIgnoreCase);
        if ((!isFireblocksController && !isFireblocksPaymentMethod) || store is null ||
            HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method))
        {
            await next();
            return;
        }
        await using var lease = await guard.LockAsync(store.Id, http.RequestAborted);
        http.Items[LeaseKey] = store.Id;
        try
        {
            var fresh = await stores.FindStore(store.Id);
            if (fresh is null) { context.Result = new NotFoundResult(); return; }
            http.SetStoreData(fresh);
            if (HttpMethods.IsDelete(http.Request.Method) &&
                string.Equals(context.RouteData.Values["paymentMethodId"]?.ToString(), "FIREBLOCKS-FLOW", StringComparison.OrdinalIgnoreCase))
            {
                context.Result = new BadRequestObjectResult("Disable checkout instead. To clear Fireblocks setup use the explicitly confirmed reset in store settings.");
                return;
            }
            await next();
        }
        finally { http.Items.Remove(LeaseKey); }
    }
}
