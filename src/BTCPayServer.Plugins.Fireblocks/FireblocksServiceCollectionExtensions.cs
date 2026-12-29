using BTCPayServer.Payments;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using BTCPayServer.Plugins.Fireblocks.Payments;
using BTCPayServer.Plugins.Fireblocks.Wallets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BTCPayServer.Plugins.Fireblocks;

public static class FireblocksServiceCollectionExtensions
{
    public const string FlowHttpClient = "BTCPayServer.Plugins.Fireblocks.Flow";
    public const string LocalFlowHttpClient = "BTCPayServer.Plugins.Fireblocks.Flow.LocalFake";

    public static IServiceCollection AddFireblocksPaymentMethod(this IServiceCollection services)
    {
        services.AddPluginDbContext<FireblocksDbContext>();
        services.TryAddSingleton<IStoreConfigurationWriter, StoreConfigurationWriter>();
        services.AddHttpContextAccessor();
        services.TryAddSingleton<IFireblocksStoreGuard, FireblocksStoreGuard>();
        services.TryAddSingleton<IDynamicWalletSdk, DynamicWalletSdk>();
        services.TryAddSingleton<StoreWalletService>();
        services.TryAddSingleton<ISolanaSweepGateway, DynamicWalletSdk>();
        services.TryAddSingleton<SolanaSweepService>();
        services.AddTransient<FireblocksStoreMutationFilter>();
        services.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(options =>
            options.Filters.AddService<FireblocksStoreMutationFilter>());
        services.AddHttpClient(FlowHttpClient, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.MaxResponseContentBufferSize = 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .UseSSRFProtection();
        services.AddHttpClient(LocalFlowHttpClient, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.MaxResponseContentBufferSize = 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.TryAddSingleton<IFlowApiClient>(provider =>
        {
            var allowLocal = FlowEndpointSecurity.AllowLocalEndpoints(provider.GetRequiredService<IConfiguration>());
            return new FlowApiClient(
                provider.GetRequiredService<IHttpClientFactory>().CreateClient(
                    allowLocal ? LocalFlowHttpClient : FlowHttpClient),
                allowLocalEndpoints: allowLocal);
        });
        // Host-controlled HTTPS only. No local-fake exception and no HTTP logging:
        // RPC providers commonly put credentials in the path or query string.
        services.AddHttpClient(SolanaReceiptVerifier.HttpClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.MaxResponseContentBufferSize = 512 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5) })
            .RemoveAllLoggers().UseSSRFProtection();
        services.TryAddSingleton<ISolanaReceiptVerifier>(provider => new SolanaReceiptVerifier(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(SolanaReceiptVerifier.HttpClientName),
            provider.GetRequiredService<IConfiguration>(), provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<IFlowPaymentAttemptRepository, FlowPaymentAttemptRepository>();
        services.AddWebhookTriggerProvider<FlowReceiptWebhookProvider>();
        services.AddSingleton(new BTCPayServer.Plugins.Webhooks.Views.AvailableWebhookViewModel(
            FlowReceiptWebhookEvent.EventType, "Fireblocks Flow receipt verification changed"));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IFlowStoreConfigurationProvider, FlowStoreConfigurationProvider>();
        services.TryAddSingleton<IFlowWebhookService, FlowWebhookService>();
        services.TryAddSingleton<IFlowPaymentRecorder, BtcPayFlowPaymentRecorder>();
        services.TryAddSingleton<IFlowReconciliationService, FlowReconciliationService>();
        services.TryAddSingleton<IFlowInvoiceRecoveryService, FlowInvoiceRecoveryService>();
        services.TryAddSingleton<FlowReceiptNotificationDispatcher>();
        services.AddHostedService<FlowReconciliationHostedService>();
        services.TryAddSingleton<IFlowPaymentService, FlowPaymentService>();
        services.TryAddSingleton<IFlowInvoiceExpiryService, FlowInvoiceExpiryService>();
        services.TryAddSingleton<FireblocksPaymentMethodHandler>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPaymentMethodHandler, FireblocksPaymentMethodHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICheckoutModelExtension, FireblocksCheckoutModelExtension>());
        services.AddUIExtension("store-integrations-nav", "/Views/Shared/Fireblocks/NavExtension.cshtml");
        services.AddUIExtension("checkout-end", "/Views/Shared/Fireblocks/FireblocksMethodCheckout.cshtml");
        return services;
    }
}
