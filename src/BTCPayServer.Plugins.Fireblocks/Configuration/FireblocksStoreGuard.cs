using Microsoft.AspNetCore.Http;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using BTCPayServer.Plugins.Fireblocks.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Fireblocks.Configuration;

public interface IFireblocksStoreGuard
{
    Task<IAsyncDisposable> LockAsync(string storeId, CancellationToken cancellationToken = default, bool exclusive = false);
    Task AssertCurrentAsync(string storeId, FireblocksStoreConfig supplied, CancellationToken cancellationToken = default);
    Task ResetAsync(string storeId, bool testnet, bool confirmed, CancellationToken cancellationToken = default);
}

// A transaction-scoped PostgreSQL advisory lock covers the whole operation, including
// host writes made on separate connections. Unlike a process semaphore it protects replicas.
public sealed class FireblocksStoreGuard(ApplicationDbContextFactory stores,
    IDbContextFactory<FireblocksDbContext> attempts, IHttpContextAccessor httpContext) : IFireblocksStoreGuard
{
    public async Task<IAsyncDisposable> LockAsync(string storeId, CancellationToken cancellationToken = default, bool exclusive = false)
    {
        if (httpContext.HttpContext?.Items[FireblocksStoreMutationFilter.LeaseKey] is FireblocksStoreMutationFilter.LeaseState active && active.StoreId == storeId)
        {
            if (exclusive && !active.Exclusive)
                throw new InvalidOperationException("Fireblocks setup changes require exclusive store admission.");
            return new BorrowedLease();
        }
        var context = CreateContext();
        try
        {
            var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            var key = "fireblocks:" + storeId;
            if (exclusive)
                await context.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", cancellationToken);
            else
                await context.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock_shared(hashtextextended({key}, 0))", cancellationToken);
            return new Lease(context, transaction);
        }
        catch { await context.DisposeAsync(); throw; }
    }

    public async Task AssertCurrentAsync(string storeId, FireblocksStoreConfig supplied, CancellationToken cancellationToken = default)
    {
        await using var context = CreateContext();
        var store = await context.Stores.AsNoTracking().SingleAsync(s => s.Id == storeId, cancellationToken);
        var token = store.GetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod, onlyEnabled: true);
        var current = token is null ? null : FireblocksStoreConfig.Parse(token, JsonSerializer.CreateDefault());
        if (current is null || !JToken.DeepEquals(
            current.ToStorageToken(JsonSerializer.CreateDefault()), supplied.ToStorageToken(JsonSerializer.CreateDefault())))
            throw new FlowPaymentCreationException("Fireblocks setup changed or checkout is disabled. Reload the invoice before trying again.", false);
    }

    public async Task ResetAsync(string storeId, bool testnet, bool confirmed, CancellationToken cancellationToken = default)
    {
        if (!confirmed)
            throw new InvalidOperationException("Confirm loss of local signing access and possession of the recovery package and passphrase before resetting.");
        await using var lease = await LockAsync(storeId, cancellationToken, exclusive: true);
        await using var flow = await attempts.CreateDbContextAsync(cancellationToken);
        if (await flow.PaymentAttempts.AnyAsync(a => a.StoreId == storeId &&
            (a.State == FlowAttemptState.Creating || a.State == FlowAttemptState.Uncertain || a.State == FlowAttemptState.Created), cancellationToken))
            throw new InvalidOperationException("Reset is blocked while a Flow attempt still needs reconciliation.");

        await using var context = CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var store = await context.Stores.SingleAsync(s => s.Id == storeId, cancellationToken);
        var currentToken = store.GetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod);
        if (currentToken is not null && FireblocksStoreConfig.Parse(currentToken, JsonSerializer.CreateDefault()).UseBaseSepoliaTestnet == testnet)
            throw new InvalidOperationException("The store is already on that network. Reload settings; no reset was performed.");
        var settings = await context.StoreSettings.Where(s => s.StoreId == storeId && s.Name.StartsWith("Fireblocks.")).ToListAsync(cancellationToken);
        var legacy = settings.SingleOrDefault(s => s.Name == "Fireblocks.VaultSweeps");
        var records = ReadReconciledRecords(legacy?.Value);
        if (ReadResolvedCollectionHistory(settings.SingleOrDefault(s => s.Name == "Fireblocks.CollectionVault")?.Value) is { } collectionHistory)
            records.Add(collectionHistory);
        // Transaction records are history, never a restorable configuration profile.
        if (records.Count != 0)
        {
            var history = settings.SingleOrDefault(s => s.Name == "Fireblocks.TransactionHistory");
            if (history is null)
            {
                history = new StoreSettingData { StoreId = storeId, Name = "Fireblocks.TransactionHistory", Value = "[]" };
                context.StoreSettings.Add(history);
            }
            var archived = JArray.Parse(history.Value);
            foreach (var record in records) archived.Add(record);
            history.Value = archived.ToString(Formatting.None);
        }
        context.StoreSettings.RemoveRange(settings.Where(s => s.Name != "Fireblocks.TransactionHistory"));
        var blank = new FireblocksStoreConfig { UseBaseSepoliaTestnet = testnet, SetupId = Guid.NewGuid().ToString("N") };
        store.SetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod, blank.ToStorageToken(JsonSerializer.CreateDefault()));
        var blob = store.GetStoreBlob();
        blob.SetExcluded(FireblocksPaymentMethodHandler.PaymentMethod, true);
        store.SetStoreBlob(blob);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public static JObject? ReadResolvedCollectionHistory(string? json)
    {
        if (json is null) return null;
        try
        {
            var binding = JObject.Parse(json);
            JToken? Field(string name) => binding.GetValue(name, StringComparison.OrdinalIgnoreCase);
            if ((string?)Field("State") != "Success" || (bool?)Field("WalletConfirmed") != true ||
                string.IsNullOrEmpty((string?)Field("VaultAccountId")) ||
                (bool?)Field("ActivationRequired") == true || (bool?)Field("ActivationFailed") == true ||
                !string.IsNullOrEmpty((string?)Field("ActivationRetryKey")))
                throw new InvalidOperationException("Reset is blocked while legacy collection provisioning or activation still needs reconciliation.");
            // Preserve only historical identities, not the ready binding, address,
            // credential, signer material or an object a legacy worker could restore.
            var identifiers = new JObject();
            foreach (var name in new[] { "OperationId", "CreatedAt", "Environment", "WorkspaceFingerprint", "AssetId",
                "VaultAccountId", "AccountAttemptAt", "WalletKey", "WalletAttemptAt", "ActivationTransactionId", "ActivationRetryAt" })
                if (Field(name) is { } value) identifiers[name] = value.DeepClone();
            return new JObject { ["Kind"] = "CollectionProvisioning", ["Identifiers"] = identifiers };
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidCastException)
        {
            throw new InvalidOperationException("Legacy collection history could not be verified; reconcile it before resetting.");
        }
    }

    public static JArray ReadReconciledRecords(string? json)
    {
        if (json is null) return [];
        try
        {
            var settings = JObject.Parse(json);
            var records = settings.GetValue("Records", StringComparison.OrdinalIgnoreCase) as JArray
                ?? throw new InvalidOperationException("Legacy transfer history could not be verified; reconcile it before resetting.");
            foreach (var record in records.OfType<JObject>())
            {
                var state = (string?)record.GetValue("State", StringComparison.OrdinalIgnoreCase);
                var status = (string?)record.GetValue("ProviderStatus", StringComparison.OrdinalIgnoreCase);
                var submitted = record.GetValue("SubmittedAt", StringComparison.OrdinalIgnoreCase)?.Type is not (null or JTokenType.Null);
                if (state is not ("Completed" or "Failed" or "Expired" or "Confirmation") ||
                    (submitted && state != "Completed" && status is not ("FAILED" or "REJECTED" or "CANCELLED" or "BLOCKED" or "TIMEOUT")))
                    throw new InvalidOperationException("Reset is blocked while a legacy transfer still needs reconciliation.");
            }
            if (records.Any(r => r is not JObject)) throw new InvalidOperationException("Invalid legacy transfer history.");
            return records;
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Legacy transfer history could not be verified; reconcile it before resetting.");
        }
    }

    // Retrying individual statements could silently lose the admission lease or
    // replay only part of a reset. Fail closed; the operator can reload and retry.
    private ApplicationDbContext CreateContext() => stores.CreateContext(options =>
        options.ExecutionStrategy(dependencies => new NonRetryingExecutionStrategy(dependencies)));

    private sealed class BorrowedLease : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Lease(ApplicationDbContext context, IDbContextTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await context.DisposeAsync();
        }
    }
}
