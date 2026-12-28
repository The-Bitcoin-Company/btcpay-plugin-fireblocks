using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using BTCPayServer.Plugins.Fireblocks.Payments;
using BTCPayServer.Plugins.Fireblocks.Wallets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace BTCPayServer.Plugins.Fireblocks.Controllers;

[Area(Plugin.Area)]
[Route("stores/{storeId}/fireblocks")]
[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
public sealed class UIFireblocksController(
    IStoreConfigurationWriter storeWriter,
    FireblocksPaymentMethodHandler handler,
    IConfiguration configuration,
    IFireblocksStoreGuard? storeGuard = null,
    IFlowReconciliationService? reconciliation = null,
    IFlowPaymentAttemptRepository? attempts = null,
    StoreWalletService? wallets = null,
    ISolanaReceiptVerifier? receiptVerifier = null) : Controller
{
    // External plugin Razor views compile under /Views, not the host's area path.
    private const string ConfigureView = "/Views/UIFireblocks/Configure.cshtml";
    private StoreData CurrentStore => HttpContext.GetStoreData();

    [HttpGet]
    public async Task<IActionResult> Configure()
    {
        var stored = CurrentStore.GetPaymentMethodConfig(handler.PaymentMethodId);
        var config = stored is null ? new FireblocksStoreConfig() : handler.ParsePaymentMethodConfig(stored);
        return await SettingsView(config);
    }

    // Cookie + owning-store settings policy applies to this read-only diagnostic
    // projection as well. Never return the attempt entity/provider error/request.
    [HttpGet("receipts/{invoiceId}")]
    public async Task<IActionResult> Receipts(string invoiceId)
    {
        if (attempts is null) return NotFound();
        var history = await attempts.ListAsync(CurrentStore.Id, invoiceId, HttpContext.RequestAborted);
        return Json(history.Select(a => new FlowReceiptVerificationResult(a.Id,
            a.VerificationObservedAt is null ? "not_observed" : a.VerificationState.ToString().ToLowerInvariant(),
            a.VerificationReason.ToString(), a.VerificationObservedAt, a.VerificationRevision,
            a.ReportedAmountAtomic, a.VerifiedAmountAtomic, a.VerificationRetryAt)));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Configure(FireblocksStoreConfigViewModel model)
    {
        var stored = CurrentStore.GetPaymentMethodConfig(handler.PaymentMethodId);
        var previous = stored is null ? null : handler.ParsePaymentMethodConfig(stored);
        var config = new FireblocksStoreConfig
        {
            UseBaseSepoliaTestnet = model.UseBaseSepoliaTestnet,
            EnvironmentId = model.EnvironmentId,
            ApiEndpoint = model.ApiEndpoint,
            ApiCredential = model.ApiCredential ?? string.Empty,
            WebhookSecret = model.WebhookSecret ?? string.Empty,
            AcceptedRiskStates = model.AcceptedRiskStates,
            HostedPaymentBaseUrl = model.HostedPaymentBaseUrl,
            SolanaDestinationAddress = model.SolanaDestinationAddress,
            PaymentExpiryMinutes = model.PaymentExpiryMinutes,
            MerchantFeeEnabled = model.MerchantFeeEnabled,
            MerchantFeeBasisPoints = model.MerchantFeeBasisPoints
        };
        config.PreserveCredential(previous);
        if (FireblocksStoreConfig.NetworkChangeError(config, previous) is { } networkError)
            ModelState.AddModelError(nameof(config.UseBaseSepoliaTestnet), networkError);
        else if (config.UseBaseSepoliaTestnet && previous is null && wallets is not null &&
            await wallets.HasSetupAsync(CurrentStore.Id, HttpContext.RequestAborted))
            ModelState.AddModelError(nameof(config.UseBaseSepoliaTestnet), StoreWalletService.NetworkChangeError);
        foreach (var error in config.Validate(FlowEndpointSecurity.AllowLocalEndpoints(configuration)))
            ModelState.AddModelError(error.Field, error.Message);
        if (!ModelState.IsValid)
        {
            ModelState.SetModelValue(nameof(model.ApiCredential), null, null);
            ModelState.SetModelValue(nameof(model.WebhookSecret), null, null);
            model.IsConfigured = stored is not null;
            model.SavedTestnet = previous?.UseBaseSepoliaTestnet ?? false;
            model.ApiCredential = string.Empty;
            model.HasApiCredential = !string.IsNullOrEmpty(config.ApiCredential);
            model.WebhookSecret = string.Empty;
            model.HasWebhookSecret = !string.IsNullOrEmpty(config.WebhookSecret);
            return await SettingsView(config, model);
        }

        CurrentStore.SetPaymentMethodConfig(handler.PaymentMethodId, config.ToStorageToken(handler.Serializer));
        var storeBlob = CurrentStore.GetStoreBlob();
        storeBlob.SetExcluded(handler.PaymentMethodId, !model.Enabled);
        CurrentStore.SetStoreBlob(storeBlob);
        await storeWriter.Update(CurrentStore);
        TempData[WellKnownTempData.SuccessMessage] = "Fireblocks Flow settings saved.";
        return RedirectToAction(nameof(Configure), new { storeId = CurrentStore.Id });
    }

    [HttpPost("reset-network")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetNetwork(bool useBaseSepoliaTestnet, bool confirmed,
        bool resetAnyway = false, bool acceptManualAccounting = false, string? expectedAttempts = null)
    {
        if (storeGuard is null) throw new InvalidOperationException("Store reset guard is unavailable.");
        try
        {
            if (confirmed && reconciliation is not null && attempts is not null)
            {
                var status = await storeGuard.GetResetStatusAsync(CurrentStore.Id, HttpContext.RequestAborted);
                foreach (var invoiceId in status.Attempts.Select(a => a.InvoiceId).Distinct())
                foreach (var attempt in await attempts.ListAsync(CurrentStore.Id, invoiceId, HttpContext.RequestAborted))
                    if (attempt.State == FlowAttemptState.Created && attempt.FlowId is not null)
                        await reconciliation.ReconcileAsync(CurrentStore.Id, attempt.FlowId, HttpContext.RequestAborted);
            }
            await storeGuard.ResetAsync(CurrentStore.Id, useBaseSepoliaTestnet, confirmed, HttpContext.RequestAborted,
                resetAnyway, acceptManualAccounting, expectedAttempts);
            TempData[WellKnownTempData.SuccessMessage] = "Fireblocks setup reset. Checkout is disabled; configure the new network from blank settings.";
        }
        catch (InvalidOperationException exception)
        {
            // Render on this store's page instead of leaving an unread TempData
            // error that could appear on an unrelated store settings page later.
            ModelState.Remove(nameof(FireblocksStoreConfigViewModel.UseBaseSepoliaTestnet));
            ModelState.AddModelError(string.Empty, exception.Message);
            var stored = CurrentStore.GetPaymentMethodConfig(handler.PaymentMethodId);
            var config = stored is null ? new FireblocksStoreConfig() : handler.ParsePaymentMethodConfig(stored);
            return await SettingsView(config);
        }
        return RedirectToAction(nameof(Configure), new { storeId = CurrentStore.Id });
    }

    private async Task<ViewResult> SettingsView(FireblocksStoreConfig config, FireblocksStoreConfigViewModel? model = null)
    {
        model ??= ToViewModel(config, CurrentStore);
        ViewData["ReceiptConfigurationError"] = !config.UseBaseSepoliaTestnet &&
            (receiptVerifier is null || receiptVerifier.ConfigurationError is not null);
        model.ResetStatus = storeGuard is null ? FireblocksResetStatus.Empty :
            await storeGuard.GetResetStatusAsync(CurrentStore.Id, HttpContext.RequestAborted);
        model.SetupId = config.SetupId;
        if (wallets is not null)
            model.Wallet = await wallets.GetStatusAsync(CurrentStore.Id, HttpContext.RequestAborted);
        return View(ConfigureView, model);
    }

    private static FireblocksStoreConfigViewModel ToViewModel(FireblocksStoreConfig config, StoreData store) => new()
    {
        IsConfigured = store.GetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod) is not null,
        UseBaseSepoliaTestnet = config.UseBaseSepoliaTestnet,
        SavedTestnet = config.UseBaseSepoliaTestnet,
        Enabled = store.GetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod, onlyEnabled: true) is not null,
        EnvironmentId = config.EnvironmentId,
        ApiEndpoint = config.ApiEndpoint,
        ApiCredential = string.Empty,
        HasApiCredential = !string.IsNullOrEmpty(config.ApiCredential),
        WebhookSecret = string.Empty,
        HasWebhookSecret = !string.IsNullOrEmpty(config.WebhookSecret),
        AcceptedRiskStates = config.AcceptedRiskStates,
        HostedPaymentBaseUrl = config.HostedPaymentBaseUrl,
        SolanaDestinationAddress = config.SolanaDestinationAddress,
        PaymentExpiryMinutes = config.PaymentExpiryMinutes,
        MerchantFeeEnabled = config.MerchantFeeEnabled,
        MerchantFeeBasisPoints = config.MerchantFeeBasisPoints
    };
}
