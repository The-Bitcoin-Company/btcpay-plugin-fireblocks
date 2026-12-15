using Microsoft.AspNetCore.Http;
using BTCPayServer;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using BTCPayServer.Plugins.Fireblocks.Payments;
using BTCPayServer.Plugins.Fireblocks.Wallets;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Fireblocks.Configuration;

public interface IFireblocksStoreGuard
{
    Task<IAsyncDisposable> LockAsync(string storeId, CancellationToken cancellationToken = default, bool exclusive = false);
    Task AssertCurrentAsync(string storeId, FireblocksStoreConfig supplied, CancellationToken cancellationToken = default);
    Task<FireblocksResetStatus> GetResetStatusAsync(string storeId, CancellationToken cancellationToken = default);
    Task ResetAsync(string storeId, bool testnet, bool confirmed, CancellationToken cancellationToken = default,
        bool resetAnyway = false, bool acceptManualAccounting = false, string? expectedAttempts = null);
}

// A transaction-scoped PostgreSQL advisory lock covers the whole operation, including
// host writes made on separate connections. Unlike a process semaphore it protects replicas.
public sealed class FireblocksStoreGuard(ApplicationDbContextFactory stores,
    IDbContextFactory<FireblocksDbContext> attempts, IHttpContextAccessor httpContext, TimeProvider? timeProvider = null) : IFireblocksStoreGuard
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

    public async Task<FireblocksResetStatus> GetResetStatusAsync(string storeId, CancellationToken cancellationToken = default)
    {
        await using var flow = await attempts.CreateDbContextAsync(cancellationToken);
        var outstanding = await flow.PaymentAttempts.AsNoTracking().Where(a => a.StoreId == storeId &&
            (a.State == FlowAttemptState.Creating || a.State == FlowAttemptState.Uncertain || a.State == FlowAttemptState.Created))
            .ToArrayAsync(cancellationToken);
        await using var context = CreateContext();
        var invoiceIds = outstanding.Select(a => a.InvoiceId).Distinct().ToArray();
        var invoices = await context.Invoices.AsNoTracking().Where(i => i.StoreDataId == storeId && invoiceIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, cancellationToken);
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var blockers = outstanding.Select(a =>
        {
            DateTimeOffset? eligibleAt = null;
            if (invoices.TryGetValue(a.InvoiceId, out var invoice) && invoice.Status == InvoiceData.Expired)
            {
                try
                {
                    var expiry = invoice.GetBlob()?.ExpirationTime;
                    if (expiry is { } deadline && deadline != default)
                        eligibleAt = deadline.AddHours(1);
                }
                catch (Exception ex) when (ex is JsonException or NBitcoin.JsonConverters.JsonObjectException or FormatException or ArgumentException) { }
            }
            var attemptGrace = a.CreatedAt.AddHours(1);
            if (eligibleAt is { } at && attemptGrace > at) eligibleAt = attemptGrace;
            // Do not display raw provider errors, IDs or URLs: only locally-generated
            // diagnostics/statuses are useful here, and old data may contain secrets.
            var evidence = a.SettlementTransactionId is not null ? "Settlement transaction reserved; accounting may be incomplete. " : "";
            evidence += a.ProviderStatus switch
            {
                "broadcasted" or "source_detected" or "source_confirmed" => "Provider reports funds sent or detected. ",
                _ => "No absence of payment has been established. "
            };
            if (a.Error?.StartsWith("Provider evidence: ", StringComparison.Ordinal) == true)
                evidence += a.Error;
            return new FireblocksResetBlocker(a.Id, a.InvoiceId, a.State, evidence, eligibleAt, eligibleAt <= now);
        }).ToArray();
        string? legacyError = null;
        var settings = await context.StoreSettings.AsNoTracking().Where(s => s.StoreId == storeId &&
            (s.Name == "Fireblocks.VaultSweeps" || s.Name == "Fireblocks.CollectionVault")).ToListAsync(cancellationToken);
        try
        {
            ReadReconciledRecords(settings.SingleOrDefault(s => s.Name == "Fireblocks.VaultSweeps")?.Value);
            ReadResolvedCollectionHistory(settings.SingleOrDefault(s => s.Name == "Fireblocks.CollectionVault")?.Value);
        }
        catch (InvalidOperationException exception) { legacyError = exception.Message; }
        try { await SweepJournal.AssertResolvedAsync(context, storeId, cancellationToken); }
        catch (WalletSetupException exception) { legacyError = exception.Message; }
        return new(blockers, legacyError);
    }

    public async Task ResetAsync(string storeId, bool testnet, bool confirmed, CancellationToken cancellationToken = default,
        bool resetAnyway = false, bool acceptManualAccounting = false, string? expectedAttempts = null)
    {
        if (!confirmed)
            throw new InvalidOperationException("Confirm loss of local signing access and possession of the recovery package and passphrase before resetting.");
        await using var lease = await LockAsync(storeId, cancellationToken, exclusive: true);
        var status = await GetResetStatusAsync(storeId, cancellationToken);
        await using var context = CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        if (resetAnyway)
        {
            // Host invoice workers do not use store admission. Lock the actual
            // invoice rows before the authoritative expiry/status recheck.
            foreach (var invoiceId in status.Attempts.Select(a => a.InvoiceId).Distinct().Order(StringComparer.Ordinal))
                await context.Database.ExecuteSqlInterpolatedAsync($"""
                    SELECT 1 FROM "Invoices" WHERE "Id" = {invoiceId} AND "StoreDataId" = {storeId} FOR UPDATE
                    """, cancellationToken);
            status = await GetResetStatusAsync(storeId, cancellationToken);
        }
        if (status.LegacyBlocker is not null) throw new InvalidOperationException(status.LegacyBlocker);
        if (status.Attempts.Count != 0 && (!resetAnyway || !acceptManualAccounting || !status.CanOverride ||
            !string.Equals(expectedAttempts, status.Confirmation, StringComparison.Ordinal)))
            throw new InvalidOperationException("Reset is blocked by this store's unresolved Flow attempts listed below. Reconcile with the provider, or review Reset anyway after every affected invoice has been expired for one hour. Reload if the attempt list changed.");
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
        context.StoreSettings.RemoveRange(settings.Where(s => s.Name != "Fireblocks.TransactionHistory" && s.Name != SweepJournal.HistoryKey));
        var blank = new FireblocksStoreConfig { UseBaseSepoliaTestnet = testnet, SetupId = Guid.NewGuid().ToString("N") };
        store.SetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod, blank.ToStorageToken(JsonSerializer.CreateDefault()));
        var blob = store.GetStoreBlob();
        blob.SetExcluded(FireblocksPaymentMethodHandler.PaymentMethod, true);
        store.SetStoreBlob(blob);
        await context.SaveChangesAsync(cancellationToken);
        // Both contexts use the host database. Use this transaction for the history
        // transition as well: a crash cannot leave erased credentials with a polling
        // attempt, or retire an attempt while leaving the old checkout active.
        foreach (var blocker in status.Attempts)
        {
            var changed = await context.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "Fireblocks".fireblocks_payment_attempts
                SET state = {(int)FlowAttemptState.ManualReconciliationRequired}
                WHERE id = {blocker.AttemptId} AND store_id = {storeId}
                  AND state IN (0, 1, 2)
                """, cancellationToken);
            if (changed != 1) throw new InvalidOperationException("Flow attempts changed during reset. Reload and review them again.");
        }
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
