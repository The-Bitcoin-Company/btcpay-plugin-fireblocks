using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Payments;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.Fireblocks.Wallets;

public sealed record StoreWalletStatus(bool SignerInstalled, string? BindingId, string? Address)
{
    public bool HasLocalSetup => BindingId is not null;
}

public sealed record WalletSigningAccess(string BindingId, string Address, WalletRecoveryData Wallet, string Token);

public sealed class StoreWalletService(ApplicationDbContextFactory stores, IFireblocksStoreGuard guard,
    IDataProtectionProvider protection, IDynamicWalletSdk sdk)
{
    private const string SettingName = "Fireblocks.ServerWallet";
    private const string LegacySweepSetting = "Fireblocks.VaultSweeps";
    public const string NetworkChangeError = "Reset Fireblocks setup and change network before selecting Base Sepolia with a local Solana wallet.";

    public async Task<StoreWalletStatus> GetStatusAsync(string storeId, CancellationToken cancellationToken)
    {
        await using var context = stores.CreateContext();
        var row = await FindAsync(context, storeId, cancellationToken);
        if (row is null) return new(sdk.IsInstalled, null, null);
        var binding = JsonSerializer.Deserialize<WalletBinding>(row.Value, WalletRecoveryPackage.Json)!;
        try
        {
            var state = Unprotect(storeId, binding);
            var address = state.Wallet.Validate(state.Wallet.EnvironmentId!);
            return new(sdk.IsInstalled, binding.Id, address);
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException or WalletSetupException)
        {
            // Lost/unreadable key ring does not prevent checkout or detaching.
            return new(sdk.IsInstalled, binding.Id, null);
        }
    }

    public async Task<bool> HasSetupAsync(string storeId, CancellationToken cancellationToken = default)
    {
        await using var context = stores.CreateContext();
        return await context.StoreSettings.AnyAsync(s => s.StoreId == storeId && s.Name == SettingName, cancellationToken);
    }

    public async Task<byte[]> GenerateAsync(string storeId, string? setupId, string? environmentId, string? token,
        string? passphrase, CancellationToken cancellationToken)
    {
        var environment = ValidateInputs(environmentId, token, passphrase);
        await using (var context = stores.CreateContext())
            await RequireUnoccupiedSolanaStoreAsync(context, storeId, setupId, token!, cancellationToken);
        // No persistence or address selection, even if the response is abandoned.
        var wallet = await sdk.CreateAsync(environment, token!, cancellationToken);
        wallet.Validate(environment);
        return WalletRecoveryPackage.Encrypt(wallet, passphrase!);
    }

    public async Task ActivateAsync(string storeId, string? setupId, string? environmentId, string? token,
        string? passphrase, byte[] package, CancellationToken cancellationToken)
    {
        var environment = ValidateInputs(environmentId, token, passphrase);
        await using (var context = stores.CreateContext())
            await RequireUnoccupiedSolanaStoreAsync(context, storeId, setupId, token!, cancellationToken);
        var wallet = WalletRecoveryPackage.Decrypt(package, passphrase!);
        var address = wallet.Validate(environment);
        await sdk.VerifyAsync(wallet, environment, token!, cancellationToken);

        // The slow provider proof is outside store admission. Revalidate under
        // the reset/write lock before making any local change.
        await using var storeLease = await guard.LockAsync(storeId, cancellationToken, exclusive: true);
        var fingerprint = Fingerprint(address);
        await using var walletLease = await guard.LockAsync(WalletLockKey(address), cancellationToken, exclusive: true);
        await using var write = stores.CreateContext();
        await RequireUnoccupiedSolanaStoreAsync(write, storeId, setupId, token!, cancellationToken);
        await SweepJournal.AssertWalletResolvedAsync(write, address, cancellationToken);
        var matching = await write.StoreSettings.FromSqlInterpolated($"""
            SELECT * FROM "StoreSettings" WHERE "Name" = {SettingName} AND "Value"->>'fingerprint' = {fingerprint}
            """).AnyAsync(cancellationToken);
        if (matching)
            throw new WalletSetupException("This wallet already has a local owner on this BTCPay installation.");
        var bindingId = Guid.NewGuid().ToString("N");
        var protectedState = Protect(storeId, bindingId, new(wallet, token!));
        var binding = new WalletBinding(bindingId, fingerprint, protectedState);
        write.StoreSettings.Add(new StoreSettingData
        {
            StoreId = storeId, Name = SettingName, Value = JsonSerializer.Serialize(binding, WalletRecoveryPackage.Json)
        });
        // One atomic row contains all signing access. Reset removes it in the
        // same transaction as the rest of the Fireblocks store settings.
        await write.SaveChangesAsync(cancellationToken);
    }

    public async Task ClearAsync(string storeId, string? bindingId, bool confirmed, CancellationToken cancellationToken)
    {
        if (!confirmed) throw new WalletSetupException("Confirm that this store should lose local signing access.");
        await using var lease = await guard.LockAsync(storeId, cancellationToken, exclusive: true);
        await using var context = stores.CreateContext();
        var row = await FindAsync(context, storeId, cancellationToken);
        if (row is null || JsonSerializer.Deserialize<WalletBinding>(row.Value, WalletRecoveryPackage.Json)?.Id != bindingId)
            throw new WalletSetupException("The wallet setup changed. Reload this store's settings before clearing.");
        await SweepJournal.AssertResolvedAsync(context, storeId, cancellationToken);
        var legacy = await context.StoreSettings.SingleOrDefaultAsync(s => s.StoreId == storeId && s.Name == LegacySweepSetting, cancellationToken);
        try { FireblocksStoreGuard.ReadReconciledRecords(legacy?.Value); }
        catch (InvalidOperationException)
        {
            throw new WalletSetupException("Clear is blocked while a legacy transfer still needs reconciliation.");
        }
        context.StoreSettings.Remove(row);
        var sweepSetup = await context.StoreSettings.Where(s => s.StoreId == storeId &&
            (s.Name == SweepJournal.RecipientKey || s.Name == SweepJournal.ReviewKey)).ToListAsync(cancellationToken);
        context.StoreSettings.RemoveRange(sweepSetup);
        await context.SaveChangesAsync(cancellationToken);
    }

    public static string WalletLockKey(string address) => "server-wallet:" + Fingerprint(address);
    private static string Fingerprint(string address) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(address)));

    public async Task<bool> IsSolanaStoreAsync(string storeId, CancellationToken ct)
    {
        await using var db = stores.CreateContext();
        var store = await db.Stores.AsNoTracking().SingleOrDefaultAsync(s => s.Id == storeId, ct);
        if (store is null) return false;
        var token = store.GetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod);
        return token is null || !FireblocksStoreConfig.Parse(token, Newtonsoft.Json.JsonSerializer.CreateDefault()).UseBaseSepoliaTestnet;
    }

    // Caller holds exclusive store admission for the full execution. Public
    // settlement addresses never participate in resolving signing authority.
    public async Task<WalletSigningAccess> GetSigningAccessAsync(string storeId, CancellationToken ct)
    {
        if (!await IsSolanaStoreAsync(storeId, ct))
            throw new WalletSetupException("Sweeps are available only on Solana mainnet, not Base Sepolia.");
        if (!sdk.IsInstalled) throw new WalletSetupException("The optional wallet signer is not installed.");
        await using var db = stores.CreateContext();
        var row = await FindAsync(db, storeId, ct) ?? throw new WalletSetupException("This store has no active signer. A receiving address does not confer spending authority.");
        try
        {
            var binding = JsonSerializer.Deserialize<WalletBinding>(row.Value, WalletRecoveryPackage.Json)!;
            var state = Unprotect(storeId, binding);
            return new(binding.Id, state.Wallet.Validate(state.Wallet.EnvironmentId!), state.Wallet, state.Token);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            throw new WalletSetupException("Local signing state is unreadable. Restore the wallet before spending.");
        }
    }

    private static async Task RequireUnoccupiedSolanaStoreAsync(ApplicationDbContext context, string storeId,
        string? setupId, string walletToken, CancellationToken cancellationToken)
    {
        var store = await context.Stores.AsNoTracking().SingleOrDefaultAsync(s => s.Id == storeId, cancellationToken);
        if (store is null) throw new WalletSetupException("The store no longer exists.");
        var configToken = store.GetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod);
        var config = configToken is null ? null : FireblocksStoreConfig.Parse(configToken, Newtonsoft.Json.JsonSerializer.CreateDefault());
        if (config?.UseBaseSepoliaTestnet == true)
            throw new WalletSetupException("The Solana server wallet is not available on a Base Sepolia store.");
        if (walletToken == config?.ApiCredential || walletToken == config?.WebhookSecret)
            throw new WalletSetupException("Use a dedicated wallet token, not this store's Flow token or webhook secret.");
        if ((config?.SetupId ?? string.Empty) != (setupId ?? string.Empty))
            throw new WalletSetupException("The Fireblocks network setup changed. Reload the store settings and try again.");
        if (await FindAsync(context, storeId, cancellationToken) is not null)
            throw new WalletSetupException("This store already has a local wallet setup. Clear it explicitly before activating any wallet.");
    }

    private static Task<StoreSettingData?> FindAsync(ApplicationDbContext context, string storeId, CancellationToken cancellationToken) =>
        context.StoreSettings.SingleOrDefaultAsync(s => s.StoreId == storeId && s.Name == SettingName, cancellationToken);

    private static string ValidateInputs(string? environmentId, string? token, string? passphrase)
    {
        WalletRecoveryPackage.ValidatePassphrase(passphrase);
        if (!Guid.TryParseExact(environmentId?.Trim(), "D", out var environment) || environment == Guid.Empty)
            throw new WalletSetupException("Enter the UUID of the expected Dynamic wallet environment.");
        if (string.IsNullOrEmpty(token) || token.Length > 4096 || token.Any(c => c is < '!' or > '~'))
            throw new WalletSetupException("Enter a dedicated Dynamic wallet API token without whitespace.");
        return environment.ToString("D");
    }

    private IDataProtector Protector(string storeId, string bindingId) =>
        protection.CreateProtector("BTCPayServer.Plugins.Fireblocks.ServerWallet.v1", storeId, bindingId);

    private string Protect(string storeId, string bindingId, WalletState state)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(state, WalletRecoveryPackage.Json);
        try { return Convert.ToBase64String(Protector(storeId, bindingId).Protect(plaintext)); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private WalletState Unprotect(string storeId, WalletBinding binding)
    {
        var plaintext = Protector(storeId, binding.Id).Unprotect(Convert.FromBase64String(binding.ProtectedState));
        try { return JsonSerializer.Deserialize<WalletState>(plaintext, WalletRecoveryPackage.Json) ?? throw new CryptographicException(); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private sealed record WalletBinding(string Id, string Fingerprint, string ProtectedState);
    private sealed record WalletState(WalletRecoveryData Wallet, string Token);
}
