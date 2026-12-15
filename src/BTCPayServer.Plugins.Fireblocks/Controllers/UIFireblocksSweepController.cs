using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using BTCPayServer.Plugins.Fireblocks.Wallets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.Fireblocks.Controllers;

[Area(Plugin.Area)]
[Route("stores/{storeId}/fireblocks/sweeps")]
[Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[AutoValidateAntiforgeryToken]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(8192)]
public sealed class UIFireblocksSweepController(SolanaSweepService sweeps) : Controller
{
    private string StoreId => HttpContext.GetStoreData().Id;

    [HttpGet]
    public async Task<IActionResult> Index()
    {
        try { return View("/Views/UIFireblocksSweep/Index.cshtml", await sweeps.GetAsync(StoreId, HttpContext.RequestAborted)); }
        catch (WalletSetupException ex) { return BadRequest(ex.Message); }
    }

    [HttpPost("recipient")]
    public Task<IActionResult> Recipient([FromForm] string? address) => Run(async () =>
    {
        await sweeps.SaveRecipientAsync(StoreId, address, HttpContext.RequestAborted);
        return "Sweep recipient saved. No funds moved and checkout is unchanged.";
    });

    [HttpPost("review")]
    public Task<IActionResult> Review([FromForm] string? amount) => Run(async () =>
    {
        await sweeps.ReviewAsync(StoreId, amount, HttpContext.RequestAborted);
        return "Review the exact destination, amount and fees before confirming.";
    });

    [HttpPost("confirm")]
    public Task<IActionResult> Confirm([FromForm] string? reviewId, [FromForm] bool confirmed) => Run(async () =>
    {
        var result = await sweeps.ConfirmAsync(StoreId, reviewId, confirmed, HttpContext.RequestAborted);
        return Message(result);
    });

    [HttpPost("track")]
    public Task<IActionResult> Track([FromForm] string id) => Run(async () =>
        Message(await sweeps.TrackAsync(StoreId, id, HttpContext.RequestAborted)));

    private static string Message(SweepRecord record) => record.State switch
    {
        "Succeeded" => "Verified success: the original transaction is finalized.",
        "Failed" => "Verified failure: the original transaction finalized with an error. Transaction fees may have been charged.",
        _ => "Pending reconciliation. Do not send a replacement payment; track the original signature."
    };

    private async Task<IActionResult> Run(Func<Task<string>> action)
    {
        try { TempData["SweepMessage"] = await action(); }
        catch (WalletSetupException ex) { TempData["SweepError"] = ex.Message; }
        return RedirectToAction(nameof(Index), new { storeId = StoreId });
    }
}
