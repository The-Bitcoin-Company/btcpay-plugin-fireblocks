using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using BTCPayServer.Plugins.Fireblocks.Wallets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.Fireblocks.Controllers;

[Area(Plugin.Area)]
[Route("stores/{storeId}/fireblocks/wallet")]
[Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[AutoValidateAntiforgeryToken]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(144 * 1024)]
[RequestFormLimits(MultipartBodyLengthLimit = 144 * 1024, MemoryBufferThreshold = 144 * 1024,
    ValueCountLimit = 12, ValueLengthLimit = 4096)]
public sealed class UIFireblocksWalletController(StoreWalletService wallets) : Controller
{
    private const string GenerationWarning = " If Dynamic already created a wallet, trying again may create another one. Fireblocks Flow did not select its address.";

    [HttpPost("generate")]
    public async Task<IActionResult> Generate([FromForm] string? setupId, [FromForm] string? walletEnvironment,
        [FromForm] string? walletToken, [FromForm] string? recoveryPassphrase)
    {
        Response.Headers.CacheControl = "no-store, private";
        Response.Headers.Pragma = "no-cache";
        try
        {
            var package = await wallets.GenerateAsync(StoreId, setupId, walletEnvironment, walletToken,
                recoveryPassphrase, HttpContext.RequestAborted);
            return File(package, "application/octet-stream", "fireblocks-solana-wallet-v1.fbw");
        }
        catch (WalletSetupException exception) { return Back(exception.Message + GenerationWarning, error: true); }
    }

    [HttpPost("activate")]
    public async Task<IActionResult> Activate([FromForm] string? setupId, [FromForm] string? walletEnvironment,
        [FromForm] string? walletToken, [FromForm] string? recoveryPassphrase, IFormFile? recoveryPackage)
    {
        try
        {
            if (recoveryPackage is null || recoveryPackage.Length is <= 0 or > WalletRecoveryPackage.MaxBytes)
                throw new WalletSetupException("Choose a recovery package no larger than 128 KiB.");
            // Only already-encrypted package bytes are accepted. Avoid stream or
            // filename reuse; the credentials are form fields, never file paths.
            var package = new byte[(int)recoveryPackage.Length];
            await using var stream = recoveryPackage.OpenReadStream();
            await stream.ReadExactlyAsync(package, HttpContext.RequestAborted);
            await wallets.ActivateAsync(StoreId, setupId, walletEnvironment, walletToken, recoveryPassphrase, package,
                HttpContext.RequestAborted);
            return Back("Solana wallet active. Checkout and spending settings were not changed.");
        }
        catch (WalletSetupException exception) { return Back(exception.Message, error: true); }
        catch (EndOfStreamException) { return Back("The recovery package upload was incomplete.", error: true); }
    }

    [HttpPost("clear")]
    public async Task<IActionResult> Clear([FromForm] string? bindingId, [FromForm] bool confirmed)
    {
        try
        {
            await wallets.ClearAsync(StoreId, bindingId, confirmed, HttpContext.RequestAborted);
            return Back("Local signing access detached. Checkout and the recovery package are unchanged.");
        }
        catch (WalletSetupException exception) { return Back(exception.Message, error: true); }
    }

    private string StoreId => HttpContext.GetStoreData().Id;
    internal static string StatusKey(string storeId, bool error) => $"Fireblocks.Wallet.{storeId}.{(error ? "error" : "success")}";

    private IActionResult Back(string message, bool error = false)
    {
        TempData[StatusKey(StoreId, error)] = message;
        return RedirectToAction(nameof(UIFireblocksController.Configure), "UIFireblocks", new { storeId = StoreId });
    }
}
