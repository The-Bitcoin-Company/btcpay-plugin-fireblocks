using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.Fireblocks.Wallets;

[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
public sealed record SweepQuote(ulong AvailableAtomic, ulong SolLamports, ulong FeeLamports, ulong RentLamports);
public sealed record SignedSweep(string Signature, string Transaction);
public sealed record SweepReview(string Id, string BindingId, string RecipientVersion, string Source, string Recipient,
    ulong AmountAtomic, SweepQuote Quote, DateTimeOffset ExpiresAt);
public sealed record SweepRecipient(string Address, string Version);
public sealed record SweepRecord(string Id, string Source, string Recipient, ulong AmountAtomic, string Signature,
    string Transaction, string State, DateTimeOffset CreatedAt);
public sealed record SweepPage(bool CanSpend, string? Source, SweepRecipient? Recipient, SweepReview? Review, IReadOnlyList<SweepRecord> History);

public interface ISolanaSweepGateway
{
    Task<SweepQuote> QuoteAsync(string source, string recipient, ulong amount, CancellationToken cancellationToken);
    // Signing MUST NOT broadcast. The caller durably records this reply first.
    Task<SignedSweep> SignAsync(WalletSigningAccess access, string recipient, ulong amount, ulong maxFee, CancellationToken cancellationToken);
    // Reconcile and optionally replay only the identical signed transaction.
    Task<string> ReconcileAsync(SignedSweep signed, CancellationToken cancellationToken);
}

// A durable journal separate from configuration. No signer, token or recipient
// preference is stored here, and reset must never remove it.
public static class SweepJournal
{
    public const string HistoryKey = "Fireblocks.SolanaSweepHistory";
    public const string RecipientKey = "Fireblocks.SolanaSweepRecipient";
    public const string ReviewKey = "Fireblocks.SolanaSweepReview";

    public static List<SweepRecord> Read(string? json)
    {
        if (json is null) return [];
        try
        {
            var records = JsonSerializer.Deserialize<List<SweepRecord>>(json, WalletRecoveryPackage.Json) ?? throw new JsonException();
            if (records.Any(r => r is null || r.State is not ("Pending" or "Succeeded" or "Failed") ||
                string.IsNullOrEmpty(r.Signature) || string.IsNullOrEmpty(r.Source))) throw new JsonException();
            return records;
        }
        catch (JsonException) { throw new WalletSetupException("Sweep history could not be verified. Reconcile it before changing wallet setup."); }
    }

    public static async Task AssertResolvedAsync(ApplicationDbContext context, string storeId, CancellationToken cancellationToken)
    {
        var row = await context.StoreSettings.AsNoTracking().SingleOrDefaultAsync(s => s.StoreId == storeId && s.Name == HistoryKey, cancellationToken);
        if (Read(row?.Value).Any(r => r.State == "Pending"))
            throw new WalletSetupException("A Solana sweep is pending reconciliation. Track its original signature before clearing or resetting.");
    }

    public static async Task AssertWalletResolvedAsync(ApplicationDbContext context, string address, CancellationToken cancellationToken)
    {
        // Also protects against a future restore/reassignment of the same address.
        var histories = await context.StoreSettings.AsNoTracking().Where(s => s.Name == HistoryKey).Select(s => s.Value).ToListAsync(cancellationToken);
        if (histories.SelectMany(Read).Any(r => r.Source == address && r.State == "Pending"))
            throw new WalletSetupException("This wallet has a sweep pending reconciliation. Track its original signature before submitting another sweep.");
    }
}

// UI-independent execution boundary. Manual routes require a persisted review;
// a future opted-in trigger must enter here, not add another sign/send path.
public sealed class SolanaSweepService(ApplicationDbContextFactory stores, IFireblocksStoreGuard guard,
    StoreWalletService wallets, ISolanaSweepGateway gateway, TimeProvider? clock = null)
{
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    public async Task<SweepPage> GetAsync(string storeId, CancellationToken ct = default)
    {
        await using var lease = await guard.LockAsync(storeId, ct, exclusive: true);
        await using var db = stores.CreateContext();
        var status = await wallets.GetStatusAsync(storeId, ct);
        var canSpend = await wallets.IsSolanaStoreAsync(storeId, ct) && status.Address is not null && status.SignerInstalled;
        return new(canSpend, status.Address, await Load<SweepRecipient>(db, storeId, SweepJournal.RecipientKey, ct),
            await Load<SweepReview>(db, storeId, SweepJournal.ReviewKey, ct), await History(db, storeId, ct));
    }

    public async Task SaveRecipientAsync(string storeId, string? address, CancellationToken ct = default)
    {
        await using var lease = await guard.LockAsync(storeId, ct, exclusive: true);
        await wallets.GetSigningAccessAsync(storeId, ct);
        if (address is null || !FireblocksStoreConfig.IsValidSolanaAddress(address) || address != address.Trim())
            throw new WalletSetupException("Enter an exact Solana wallet address.");
        // Quote validates an on-curve wallet recipient and its token account, without signing.
        var status = await wallets.GetStatusAsync(storeId, ct);
        if (address == status.Address) throw new WalletSetupException("Choose a recipient different from the source wallet.");
        await gateway.QuoteAsync(status.Address!, address, 1, ct);
        await using var db = stores.CreateContext();
        await Put(db, storeId, SweepJournal.RecipientKey, new SweepRecipient(address, Guid.NewGuid().ToString("N")), ct);
        await Remove(db, storeId, SweepJournal.ReviewKey, ct);
        await db.SaveChangesAsync(ct);
    }

    public async Task<SweepReview> ReviewAsync(string storeId, string? amount, CancellationToken ct = default)
    {
        var atomic = ParseAmount(amount);
        await using var lease = await guard.LockAsync(storeId, ct, exclusive: true);
        var access = await wallets.GetSigningAccessAsync(storeId, ct);
        await using var walletLease = await guard.LockAsync(StoreWalletService.WalletLockKey(access.Address), ct, exclusive: true);
        await using var db = stores.CreateContext();
        await SweepJournal.AssertWalletResolvedAsync(db, access.Address, ct);
        var recipient = await Load<SweepRecipient>(db, storeId, SweepJournal.RecipientKey, ct)
            ?? throw new WalletSetupException("Save a sweep recipient first.");
        var quote = await gateway.QuoteAsync(access.Address, recipient.Address, atomic, ct);
        CheckFunds(quote, atomic);
        var review = new SweepReview(Guid.NewGuid().ToString("N"), access.BindingId, recipient.Version, access.Address,
            recipient.Address, atomic, quote, Now.AddMinutes(5));
        await Put(db, storeId, SweepJournal.ReviewKey, review, ct);
        await db.SaveChangesAsync(ct);
        return review;
    }

    public async Task<SweepRecord> ConfirmAsync(string storeId, string? reviewId, bool confirmed, CancellationToken ct = default)
    {
        if (!confirmed) throw new WalletSetupException("Review and explicitly confirm this manual transfer.");
        await using var lease = await guard.LockAsync(storeId, ct, exclusive: true);
        await using var db = stores.CreateContext();
        var history = await History(db, storeId, ct);
        // Lost HTTP response / double click: return the original, never sign again.
        if (history.SingleOrDefault(r => r.Id == reviewId) is { } existing) return existing;
        var access = await wallets.GetSigningAccessAsync(storeId, ct);
        await using var walletLease = await guard.LockAsync(StoreWalletService.WalletLockKey(access.Address), ct, exclusive: true);
        await SweepJournal.AssertWalletResolvedAsync(db, access.Address, ct);
        var recipient = await Load<SweepRecipient>(db, storeId, SweepJournal.RecipientKey, ct);
        var review = await Load<SweepReview>(db, storeId, SweepJournal.ReviewKey, ct);
        if (review is null || review.Id != reviewId || review.ExpiresAt <= Now || review.BindingId != access.BindingId ||
            review.Source != access.Address || review.Recipient != recipient?.Address || review.RecipientVersion != recipient?.Version)
            throw new WalletSetupException("The sweep review expired or wallet/recipient changed. Review again.");
        var quote = await gateway.QuoteAsync(access.Address, review.Recipient, review.AmountAtomic, ct);
        CheckFunds(quote, review.AmountAtomic);
        var maxFee = checked(review.Quote.FeeLamports + review.Quote.RentLamports);
        if (checked(quote.FeeLamports + quote.RentLamports) > maxFee)
            throw new WalletSetupException("Estimated fees increased. Review again.");
        var signed = await gateway.SignAsync(access, review.Recipient, review.AmountAtomic, maxFee, ct);
        if (string.IsNullOrEmpty(signed.Signature) || string.IsNullOrEmpty(signed.Transaction))
            throw new WalletSetupException("The signer did not return a signed transaction.");
        var record = new SweepRecord(review.Id, access.Address, review.Recipient, review.AmountAtomic,
            signed.Signature, signed.Transaction, "Pending", Now);
        history.Add(record);
        await Put(db, storeId, SweepJournal.HistoryKey, history, ct);
        await Remove(db, storeId, SweepJournal.ReviewKey, ct);
        // No broadcast until this commit succeeds. Cancellation/ambiguous commit
        // cannot send; a later track request replays the persisted bytes only.
        await db.SaveChangesAsync(ct);
        return await ReconcileLocked(db, storeId, history, record, ct);
    }

    public async Task<SweepRecord> TrackAsync(string storeId, string id, CancellationToken ct = default)
    {
        await using var lease = await guard.LockAsync(storeId, ct, exclusive: true);
        await using var db = stores.CreateContext();
        var history = await History(db, storeId, ct);
        var record = history.SingleOrDefault(r => r.Id == id) ?? throw new WalletSetupException("Sweep not found for this store.");
        await using var walletLease = await guard.LockAsync(StoreWalletService.WalletLockKey(record.Source), ct, exclusive: true);
        return await ReconcileLocked(db, storeId, history, record, ct);
    }

    private async Task<SweepRecord> ReconcileLocked(ApplicationDbContext db, string storeId, List<SweepRecord> history, SweepRecord record, CancellationToken ct)
    {
        if (record.State != "Pending") return record;
        string state;
        try { state = await gateway.ReconcileAsync(new(record.Signature, record.Transaction), ct); }
        catch (Exception ex) when (ex is WalletSetupException or HttpRequestException or OperationCanceledException)
        {
            // RPC timeout/disconnect is not failure evidence. Original identity is durable.
            return record;
        }
        if (state is not ("Succeeded" or "Failed")) return record;
        var updated = record with { State = state };
        history[history.IndexOf(record)] = updated;
        await Put(db, storeId, SweepJournal.HistoryKey, history, ct);
        await db.SaveChangesAsync(ct);
        return updated;
    }

    public static ulong ParseAmount(string? amount)
    {
        if (amount is null || amount.Length > 24 || !decimal.TryParse(amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ||
            value <= 0 || value * 1_000_000m != decimal.Truncate(value * 1_000_000m) || value * 1_000_000m > 9_007_199_254_740_991m)
            throw new WalletSetupException("Enter a positive USDC amount with at most six decimals (no rounding).");
        return (ulong)(value * 1_000_000m);
    }

    private static void CheckFunds(SweepQuote quote, ulong amount)
    {
        if (amount > quote.AvailableAtomic) throw new WalletSetupException("Insufficient available USDC in the source token account.");
        if (quote.SolLamports < checked(quote.FeeLamports + quote.RentLamports))
            throw new WalletSetupException("Insufficient SOL for transaction fees and recipient token-account creation.");
    }

    private static async Task<List<SweepRecord>> History(ApplicationDbContext db, string storeId, CancellationToken ct) =>
        SweepJournal.Read((await Row(db, storeId, SweepJournal.HistoryKey, ct))?.Value);
    private static Task<StoreSettingData?> Row(ApplicationDbContext db, string storeId, string name, CancellationToken ct) =>
        db.StoreSettings.SingleOrDefaultAsync(s => s.StoreId == storeId && s.Name == name, ct);
    private static async Task<T?> Load<T>(ApplicationDbContext db, string storeId, string name, CancellationToken ct) where T : class =>
        (await Row(db, storeId, name, ct)) is { } row ? JsonSerializer.Deserialize<T>(row.Value, WalletRecoveryPackage.Json) : null;
    private static async Task Put<T>(ApplicationDbContext db, string storeId, string name, T value, CancellationToken ct)
    {
        var row = await Row(db, storeId, name, ct);
        if (row is null) db.StoreSettings.Add(row = new StoreSettingData { StoreId = storeId, Name = name });
        row.Value = JsonSerializer.Serialize(value, WalletRecoveryPackage.Json);
    }
    private static async Task Remove(ApplicationDbContext db, string storeId, string name, CancellationToken ct)
    {
        if (await Row(db, storeId, name, ct) is { } row) db.StoreSettings.Remove(row);
    }
}
