using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Flow;
using BTCPayServer.Plugins.Fireblocks.Wallets;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Fireblocks.Payments;

public sealed class FireblocksPaymentPromptDetails
{
    public bool UseBaseSepoliaTestnet { get; init; }
    public required string AttemptId { get; init; }
    public required string FlowId { get; init; }
    public required string PaymentUrl { get; init; }
    public required decimal RequestedUsd { get; init; }
    public required long ExpiresAt { get; init; }
    public long? ProviderExpiresAt { get; init; }
}

public sealed class FireblocksPaymentDetails
{
    public string AttemptId { get; init; } = string.Empty;
    public string FlowId { get; init; } = string.Empty;
    public string TransactionId { get; init; } = string.Empty;
    public string Asset { get; init; } = string.Empty;
    public string Network { get; init; } = string.Empty;
    public string ChainId { get; init; } = string.Empty;
    public string TokenAddress { get; init; } = string.Empty;
    public int TokenDecimals { get; init; }
    public string Amount { get; init; } = string.Empty;
    public string AmountAtomic { get; init; } = string.Empty;
    public string Destination { get; init; } = string.Empty;
    public decimal RequestedUsd { get; init; }
    public decimal? CreditedUsd { get; init; }
    public long? SettlementCompletedAt { get; init; }
    public string? ReceiptProof { get; init; }
}

public sealed class FireblocksPaymentMethodHandler(
    IFlowPaymentService paymentService,
    IConfiguration? configuration = null,
    TimeProvider? timeProvider = null,
    IFlowInvoiceExpiryService? invoiceExpiryService = null,
    StoreWalletService? wallets = null) : IPaymentMethodHandler
{
    private readonly bool _allowLocalEndpoints = FlowEndpointSecurity.AllowLocalEndpoints(configuration);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public static readonly PaymentMethodId PaymentMethod = new("FIREBLOCKS-FLOW");

    public PaymentMethodId PaymentMethodId => PaymentMethod;

    public JsonSerializer Serializer { get; } = new()
    {
        ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
        NullValueHandling = NullValueHandling.Ignore
    };

    public Task BeforeFetchingRates(PaymentMethodContext context)
    {
        context.Prompt.Currency = "USD";
        context.Prompt.PaymentMethodFee = 0m;
        context.Prompt.Divisibility = 2;
        context.Prompt.RateDivisibility = 2;
        return Task.CompletedTask;
    }

    public async Task ConfigurePrompt(PaymentMethodContext context)
    {
        if (!string.Equals(context.InvoiceEntity.Currency, "USD", StringComparison.OrdinalIgnoreCase))
            throw new PaymentMethodUnavailableException("Fireblocks Flow currently supports only USD invoices.");
        if (context.InvoiceEntity.Price <= 0)
            throw new PaymentMethodUnavailableException("Fireblocks Flow requires a fixed, positive invoice amount.");
        var config = ParsePaymentMethodConfig(context.PaymentMethodConfig);
        if (!config.UseBaseSepoliaTestnet)
        {
            var hasUsdcRate = context.InvoiceEntity.TryGetRate(FireblocksStoreConfig.UsdcSymbol, out var usdcRate);
            if (hasUsdcRate && usdcRate != 1m)
                throw new PaymentMethodUnavailableException("Fireblocks Flow requires the fixed 1:1 USDC/USD accounting rate.");
            if (!hasUsdcRate)
                context.InvoiceEntity.AddRate(
                    new BTCPayServer.Rating.CurrencyPair(FireblocksStoreConfig.UsdcSymbol, "USD"), 1m);
        }

        var errors = config.Validate(_allowLocalEndpoints);
        if (errors.Count != 0)
            throw new PaymentMethodUnavailableException("Fireblocks Flow store configuration is incomplete or invalid.");

        try
        {
            var policyExpiresAt = _timeProvider.GetUtcNow().AddMinutes(config.PaymentExpiryMinutes);
            var effectiveExpiresAt = context.InvoiceEntity.ExpirationTime > policyExpiresAt
                ? policyExpiresAt : context.InvoiceEntity.ExpirationTime;

            var attempt = await paymentService.CreateOrGetPaymentLinkAsync(
                context.Store.Id,
                context.InvoiceEntity.Id,
                context.Prompt.Calculate().Due,
                effectiveExpiresAt,
                config);
            if (attempt.FlowId is null || attempt.PaymentUrl is null)
                throw new PaymentMethodUnavailableException("The persisted Flow attempt has no hosted payment link.");
            // Rejected admission must not shorten BTC/other payment methods.
            if (context.InvoiceEntity.ExpirationTime > effectiveExpiresAt)
            {
                context.InvoiceEntity.ExpirationTime = effectiveExpiresAt;
                if (invoiceExpiryService is not null)
                    await invoiceExpiryService.ShortenAsync(context.InvoiceEntity.Id, effectiveExpiresAt);
            }

            context.Prompt.Destination = attempt.PaymentUrl;
            context.Prompt.Details = JObject.FromObject(new FireblocksPaymentPromptDetails
            {
                UseBaseSepoliaTestnet = config.UseBaseSepoliaTestnet,
                AttemptId = attempt.Id,
                FlowId = attempt.FlowId,
                PaymentUrl = attempt.PaymentUrl,
                RequestedUsd = attempt.RequestedUsd,
                ExpiresAt = attempt.ExpiresAt.ToUnixTimeSeconds(),
                ProviderExpiresAt = attempt.ProviderExpiresAt?.ToUnixTimeSeconds()
            }, Serializer);
        }
        catch (FlowPaymentCreationException exception)
        {
            // The service message is already redacted. Do not attach the original
            // provider exception, which BTCPay would include in invoice logs.
            throw new PaymentMethodUnavailableException(exception.Message);
        }
    }

    public FireblocksStoreConfig ParsePaymentMethodConfig(JToken config) =>
        FireblocksStoreConfig.Parse(config, Serializer);

    object IPaymentMethodHandler.ParsePaymentMethodConfig(JToken config) => ParsePaymentMethodConfig(config);

    public FireblocksPaymentPromptDetails ParsePaymentPromptDetails(JToken details) =>
        details.ToObject<FireblocksPaymentPromptDetails>(Serializer)
        ?? throw new FormatException("Invalid Fireblocks payment prompt details");

    object IPaymentMethodHandler.ParsePaymentPromptDetails(JToken details) => ParsePaymentPromptDetails(details);

    public FireblocksPaymentDetails ParsePaymentDetails(JToken details) =>
        details.ToObject<FireblocksPaymentDetails>(Serializer) ?? new FireblocksPaymentDetails();

    object IPaymentMethodHandler.ParsePaymentDetails(JToken details) => ParsePaymentDetails(details);

    public async Task ValidatePaymentMethodConfig(PaymentMethodConfigValidationContext validationContext)
    {
        var config = ParsePaymentMethodConfig(validationContext.Config);
        var previous = validationContext.PreviousConfig is null ? null : ParsePaymentMethodConfig(validationContext.PreviousConfig);
        config.PreserveCredential(previous);
        // Older API clients editing ordinary settings omit these new fields.
        // Omission preserves this store's choice; only an explicit true opts in.
        if (validationContext.Config is JObject posted)
        {
            if (posted.GetValue(nameof(config.MerchantFeeEnabled), StringComparison.OrdinalIgnoreCase) is null)
                config.MerchantFeeEnabled = previous?.MerchantFeeEnabled ?? false;
            if (posted.GetValue(nameof(config.MerchantFeeBasisPoints), StringComparison.OrdinalIgnoreCase) is null)
                config.MerchantFeeBasisPoints = previous?.MerchantFeeBasisPoints ?? 20;
        }
        if (FireblocksStoreConfig.NetworkChangeError(config, previous) is { } networkError)
            validationContext.ModelState.AddModelError(nameof(config.UseBaseSepoliaTestnet), networkError);
        else if (config.UseBaseSepoliaTestnet && previous is null && wallets is not null &&
            await wallets.HasSetupAsync(validationContext.Store.Id))
            validationContext.ModelState.AddModelError(nameof(config.UseBaseSepoliaTestnet), StoreWalletService.NetworkChangeError);
        foreach (var error in config.Validate(_allowLocalEndpoints))
            validationContext.ModelState.AddModelError(error.Field, error.Message);

        // Preserve the exact validated token, including the write-only credential.
        // ParsePaymentMethodConfig intentionally redacts it again on GET responses.
        validationContext.Config = config.ToStorageToken(Serializer);
        validationContext.StripUnknownProperties = false;
    }
}
