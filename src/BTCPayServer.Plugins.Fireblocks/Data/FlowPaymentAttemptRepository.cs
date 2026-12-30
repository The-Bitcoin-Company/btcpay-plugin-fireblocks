using System.Text.Json;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Flow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace BTCPayServer.Plugins.Fireblocks.Data;

public interface IFlowPaymentAttemptRepository
{
    Task<FlowPaymentAttempt?> GetLatestAsync(string storeId, string invoiceId, CancellationToken cancellationToken = default);
    Task<FlowPaymentAttempt?> GetByFlowIdAsync(string storeId, string flowId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FlowPaymentAttempt>> ListAsync(string storeId, string invoiceId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FlowPaymentAttempt>> ListOutstandingAsync(int limit, CancellationToken cancellationToken = default, DateTimeOffset? eligibleAt = null);
    Task<IReadOnlyList<string>> ListSettledInvoiceIdsAsync(CancellationToken cancellationToken = default);
    Task AddAsync(FlowPaymentAttempt attempt, CancellationToken cancellationToken = default);
    Task UpdateAsync(FlowPaymentAttempt attempt, CancellationToken cancellationToken = default);
    Task UpdateReconciliationDiagnosticAsync(FlowPaymentAttempt attempt, CancellationToken cancellationToken = default);
    Task UpdateReconciliationTerminalAsync(FlowPaymentAttempt attempt, CancellationToken cancellationToken = default);
    Task<bool> RegisterReceiptCandidateAsync(FlowPaymentAttempt attempt, FlowSettlementEvidence evidence, DateTimeOffset observedAt, CancellationToken cancellationToken = default);
    Task<bool> ObserveReceiptAsync(FlowPaymentAttempt attempt, SolanaReceiptObservation observation, string? reportedAmount, DateTimeOffset observedAt, CancellationToken cancellationToken = default);
    Task<bool> ReserveSettlementAsync(FlowPaymentAttempt attempt, SolanaReceiptProof? proof, CancellationToken cancellationToken = default);
    Task<IAsyncDisposable> LockReceiptAsync(FlowPaymentAttempt attempt, string signature, CancellationToken cancellationToken = default);
    Task<bool> HasReceiptAuthorizationAsync(FlowPaymentAttempt attempt, FlowSettlementEvidence evidence, SolanaReceiptProof proof, CancellationToken cancellationToken = default);
    Task FinalizeSettlementAsync(FlowPaymentAttempt attempt, CancellationToken cancellationToken = default);
    Task<bool> AddWebhookEventAsync(FlowWebhookEvent webhookEvent, CancellationToken cancellationToken = default);
}

public sealed class FlowPaymentAttemptRepository(IDbContextFactory<FireblocksDbContext> contextFactory,
    EventAggregator? eventAggregator = null)
    : IFlowPaymentAttemptRepository
{
    public async Task<FlowPaymentAttempt?> GetLatestAsync(
        string storeId,
        string invoiceId,
        CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.PaymentAttempts.AsNoTracking()
            .Where(a => a.StoreId == storeId && a.InvoiceId == invoiceId)
            .OrderByDescending(a => a.AttemptNumber)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<FlowPaymentAttempt?> GetByFlowIdAsync(
        string storeId,
        string flowId,
        CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.PaymentAttempts.AsNoTracking()
            .SingleOrDefaultAsync(a => a.StoreId == storeId && a.FlowId == flowId, cancellationToken);
    }

    public async Task<IReadOnlyList<FlowPaymentAttempt>> ListAsync(
        string storeId,
        string invoiceId,
        CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.PaymentAttempts.AsNoTracking()
            .Where(a => a.StoreId == storeId && a.InvoiceId == invoiceId)
            .OrderBy(a => a.AttemptNumber)
            .ToArrayAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<FlowPaymentAttempt>> ListOutstandingAsync(
        int limit,
        CancellationToken cancellationToken = default,
        DateTimeOffset? eligibleAt = null)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = context.PaymentAttempts.AsNoTracking()
            .Where(a => a.FlowId != null && a.State == FlowAttemptState.Created);
        if (context.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            // SQLite is a test-only provider and cannot ORDER BY DateTimeOffset.
            var outstanding = await query.ToArrayAsync(cancellationToken);
            return outstanding.Where(a => eligibleAt is null || a.VerificationRetryAt is null || a.VerificationRetryAt <= eligibleAt)
                .OrderBy(a => a.LastReconciledAt ?? a.CreatedAt).Take(limit).ToArray();
        }
        if (eligibleAt is not null)
            query = query.Where(a => a.VerificationRetryAt == null || a.VerificationRetryAt <= eligibleAt);
        return await query
            .OrderBy(a => a.LastReconciledAt ?? a.CreatedAt)
            .Take(limit)
            .ToArrayAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> ListSettledInvoiceIdsAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.PaymentAttempts.AsNoTracking()
            .Where(a => a.State == FlowAttemptState.Settled)
            .Select(a => a.InvoiceId)
            .Distinct()
            .ToArrayAsync(cancellationToken);
    }

    public async Task AddAsync(FlowPaymentAttempt attempt, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        context.PaymentAttempts.Add(attempt);
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task UpdateAsync(FlowPaymentAttempt attempt, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var persisted = await context.PaymentAttempts.SingleAsync(a => a.Id == attempt.Id, cancellationToken);
        // This method belongs to link creation. Never let a delayed creator or
        // diagnostic caller regress a reconciled terminal state.
        if (persisted.State is FlowAttemptState.Failed or FlowAttemptState.Settled or FlowAttemptState.Cancelled or FlowAttemptState.ManualReconciliationRequired)
            return;
        persisted.State = attempt.State;
        persisted.FlowId = attempt.FlowId;
        persisted.PaymentUrl = attempt.PaymentUrl;
        persisted.ProviderExpiresAt = attempt.ProviderExpiresAt;
        persisted.Error = attempt.Error;
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task UpdateReconciliationDiagnosticAsync(
        FlowPaymentAttempt attempt,
        CancellationToken cancellationToken = default)
    {
        // ExecuteUpdate bypasses tracked concurrency tokens: a rejected stale
        // observation must not subsequently overwrite the newer review diagnostic.
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await context.PaymentAttempts
            .Where(a => a.Id == attempt.Id && a.State == FlowAttemptState.Created &&
                a.VerificationRevision == attempt.VerificationRevision)
            .ExecuteUpdateAsync(update => update
                .SetProperty(a => a.LastReconciledAt, attempt.LastReconciledAt)
                .SetProperty(a => a.ProviderStatus, attempt.ProviderStatus)
                .SetProperty(a => a.RiskStatus, attempt.RiskStatus)
                .SetProperty(a => a.Error, attempt.Error), cancellationToken);
    }

    public async Task UpdateReconciliationTerminalAsync(
        FlowPaymentAttempt attempt,
        CancellationToken cancellationToken = default)
    {
        // Check evidence and its revision in the UPDATE, not just the caller's
        // snapshot. An unreserved candidate already prevents unpaid retirement.
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await context.PaymentAttempts
            .Where(a => a.Id == attempt.Id && a.State == FlowAttemptState.Created &&
                a.VerificationRevision == attempt.VerificationRevision && a.ReportedSignature == null &&
                a.SettlementTransactionId == null && a.SettlementAmountAtomic == null &&
                a.SettlementAmount == null && a.SettlementCompletedAt == null)
            .ExecuteUpdateAsync(update => update
                .SetProperty(a => a.State, attempt.State)
                .SetProperty(a => a.LastReconciledAt, attempt.LastReconciledAt)
                .SetProperty(a => a.ProviderStatus, attempt.ProviderStatus)
                .SetProperty(a => a.RiskStatus, attempt.RiskStatus)
                .SetProperty(a => a.Error, attempt.Error), cancellationToken);
    }

    public async Task<bool> RegisterReceiptCandidateAsync(FlowPaymentAttempt attempt, FlowSettlementEvidence evidence,
        DateTimeOffset observedAt, CancellationToken cancellationToken = default)
    {
        // Malformed provider strings are never stored as claim identities. The
        // verifier will return the closed InvalidSignature reason instead.
        if (!SolanaAddress.IsCanonical(evidence.TransactionId, 64)) return true;
        var current = await WriteReceiptAsync(attempt, evidence.TransactionId, async context =>
        {
            var persisted = await context.PaymentAttempts.SingleOrDefaultAsync(a => a.Id == attempt.Id && a.StoreId == attempt.StoreId, cancellationToken);
            if (!Current(persisted, attempt)) return null;
            if (persisted!.ReportedSignature != evidence.TransactionId || persisted.ReportedAmountAtomic != evidence.AmountAtomic)
            {
                persisted.VerificationRevision++;
                persisted.VerificationState = ReceiptVerificationState.Pending;
                persisted.VerificationReason = ReceiptReason.AwaitingProvider;
                persisted.ReportedAmountAtomic = evidence.AmountAtomic;
                persisted.VerifiedAmountAtomic = null;
                persisted.VerificationObservedAt = observedAt;
                persisted.VerificationRetryAt = null;
                persisted.VerificationFailures = 0;
                persisted.ReportedSignature = evidence.TransactionId;
            }
            return persisted;
        }, cancellationToken);
        if (current is null) return false;
        CopyVerification(current, attempt);
        return true;
    }

    public async Task<bool> ObserveReceiptAsync(FlowPaymentAttempt attempt, SolanaReceiptObservation observation,
        string? reportedAmount, DateTimeOffset observedAt, CancellationToken cancellationToken = default)
    {
        // Verified is committed only together with the signature claim/reservation.
        if (observation.State == ReceiptVerificationState.Verified) return false;
        var current = await WriteReceiptAsync(attempt, attempt.ReportedSignature ?? attempt.SettlementTransactionId, async context =>
        {
            var persisted = await context.PaymentAttempts.SingleOrDefaultAsync(a => a.Id == attempt.Id && a.StoreId == attempt.StoreId, cancellationToken);
            if (!Current(persisted, attempt)) return null;
            ApplyObservation(persisted!, observation, reportedAmount, observedAt);
            return persisted;
        }, cancellationToken);
        if (current is null) return false;
        CopyVerification(current, attempt);
        return true;
    }

    public async Task<bool> ReserveSettlementAsync(FlowPaymentAttempt attempt, SolanaReceiptProof? proof,
        CancellationToken cancellationToken = default)
    {
        if (!TryProfile(attempt, out var profile, out var destination) || attempt.SettlementTransactionId is null ||
            attempt.SettlementAmountAtomic is null || attempt.SettlementAmount is not > 0) return false;
        var evidence = new FlowSettlementEvidence(attempt.SettlementTransactionId, "", attempt.SettlementAmountAtomic,
            attempt.SettlementAmount.Value, default, destination, attempt.SettlementCompletedAt);
        if (!profile.UseBaseSepoliaTestnet && (proof is null || !proof.Matches(attempt, evidence))) return false;
        var current = await WriteReceiptAsync(attempt, profile.UseBaseSepoliaTestnet ? null : attempt.SettlementTransactionId, async context =>
        {
            var persisted = await context.PaymentAttempts.SingleOrDefaultAsync(a => a.Id == attempt.Id && a.StoreId == attempt.StoreId, cancellationToken);
            if (!Current(persisted, attempt) ||
                persisted!.SettlementTransactionId is { } signature && signature != attempt.SettlementTransactionId ||
                persisted!.SettlementAmountAtomic is { } amount && amount != attempt.SettlementAmountAtomic ||
                persisted!.SettlementAmount is { } units && units != attempt.SettlementAmount) return null;
            if (!profile.UseBaseSepoliaTestnet)
            {
                // Includes historical reservations and reported competing candidates.
                if (await context.PaymentAttempts.AnyAsync(a => a.Id != attempt.Id &&
                    (a.SettlementTransactionId == attempt.SettlementTransactionId || a.ReportedSignature == attempt.SettlementTransactionId), cancellationToken)) return null;
                var serialized = JsonSerializer.Serialize(proof);
                var claim = await context.ReceiptClaims.SingleOrDefaultAsync(c => c.Network == SolanaReceiptProof.Mainnet &&
                    c.Signature == attempt.SettlementTransactionId, cancellationToken);
                if (claim is null)
                {
                    claim = new FlowReceiptClaim { Network = SolanaReceiptProof.Mainnet,
                        Signature = attempt.SettlementTransactionId, AttemptId = attempt.Id, Proof = serialized };
                    context.ReceiptClaims.Add(claim);
                }
                else if (claim.AttemptId != attempt.Id || claim.Proof is { } oldProof && oldProof != serialized &&
                    !EquivalentProof(oldProof, proof!, persisted, evidence)) return null;
                claim.Proof = serialized;
                persisted.ReceiptProof = serialized;
                ApplyObservation(persisted, new(ReceiptVerificationState.Verified, ReceiptReason.FinalizedReceipt, proof!.Gross, proof),
                    attempt.SettlementAmountAtomic, attempt.LastReconciledAt ?? DateTimeOffset.UtcNow);
            }
            persisted.SettlementTransactionId = attempt.SettlementTransactionId;
            persisted.SettlementAmountAtomic = attempt.SettlementAmountAtomic;
            persisted.SettlementAmount = attempt.SettlementAmount;
            persisted.SettlementCompletedAt = attempt.SettlementCompletedAt;
            persisted.LastReconciledAt = attempt.LastReconciledAt;
            persisted.ProviderStatus = attempt.ProviderStatus;
            persisted.RiskStatus = attempt.RiskStatus;
            persisted.Error = attempt.Error;
            return persisted;
        }, cancellationToken);
        if (current is null) return false;
        CopyVerification(current, attempt);
        return true;
    }

    // Serialize the short recording critical section with candidate/claim writes
    // across stores and processes. The existing per-store admission lease remains
    // the outer reset guard; no network RPC is performed under this signature lease.
    public async Task<IAsyncDisposable> LockReceiptAsync(FlowPaymentAttempt attempt, string signature, CancellationToken cancellationToken = default)
    {
        var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        try
        {
            var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                // ExecuteSql does not retry individual commands. This dedicated
                // lease context performs no EF queries/writes inside the transaction.
                await LockSignatureAsync(context, signature, cancellationToken);
                await LockAttemptAsync(context, attempt, cancellationToken);
                return new ReceiptLease(context, transaction);
            }
            catch { await transaction.DisposeAsync(); throw; }
        }
        catch { await context.DisposeAsync(); throw; }
    }

    private sealed record ReceiptWrite(FlowPaymentAttempt Attempt, FlowReceiptVerificationChanged? Notification);

    private async Task<FlowPaymentAttempt?> WriteReceiptAsync(FlowPaymentAttempt attempt, string? signature,
        Func<FireblocksDbContext, Task<FlowPaymentAttempt?>> update, CancellationToken ct)
    {
        await using var strategyContext = await contextFactory.CreateDbContextAsync(ct);
        var committed = await strategyContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            // Retry the whole unit with a fresh context, never statements that
            // could lose the lock or replay half of a claim/reservation commit.
            await using var context = await contextFactory.CreateDbContextAsync(ct);
            await using var transaction = await context.Database.BeginTransactionAsync(ct);
            await LockSignatureAsync(context, signature, ct);
            // Reuse the recorder's lock order. In particular, two first
            // observations at revision 0 must not both read observed_at = null.
            await LockAttemptAsync(context, attempt, ct);
            var current = await update(context);
            if (current is null) return null;
            try
            {
                // Capture eligibility from persisted before/after state BEFORE
                // SaveChanges resets OriginalValues, never from the stale caller.
                var original = context.Entry(current).OriginalValues;
                var changed = current.VerificationObservedAt is not null &&
                    (original.GetValue<DateTimeOffset?>(nameof(FlowPaymentAttempt.VerificationObservedAt)) is null ||
                     original.GetValue<long>(nameof(FlowPaymentAttempt.VerificationRevision)) != current.VerificationRevision);
                var notification = changed ? new FlowReceiptVerificationChanged(current.StoreId, current.InvoiceId,
                    FlowReceiptVerificationResult.FromAttempt(current)) : null;
                await context.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return new ReceiptWrite(current, notification);
            }
            catch (DbUpdateConcurrencyException) { return null; }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } ||
                context.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite") { return null; }
        });
        // Publication is deliberately outside ALL database retries and after
        // commit/disposal. Native BTCPay owns delivery; no loss compensation or
        // replay is attempted, and notification failure cannot retry accounting.
        if (committed?.Notification is { } notification)
        {
            try { eventAggregator?.Publish(notification); }
            catch (Exception)
            {
                // Native publication (including its logging) is best effort.
                // Never turn this committed result into an accounting retry.
            }
        }
        return committed?.Attempt;
    }

    private static Task LockAttemptAsync(FireblocksDbContext context, FlowPaymentAttempt attempt, CancellationToken ct)
    {
        if (context.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL") return Task.CompletedTask;
        return context.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT 1 FROM "Fireblocks".fireblocks_payment_attempts
            WHERE id = {attempt.Id} AND store_id = {attempt.StoreId} FOR UPDATE
            """, ct);
    }

    private static Task LockSignatureAsync(FireblocksDbContext context, string? signature, CancellationToken ct)
    {
        // SQLite is only a fixture provider; production always uses PostgreSQL.
        if (signature is null || context.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL") return Task.CompletedTask;
        var key = ReceiptLockKey(signature);
        return context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }

    public static string ReceiptLockKey(string signature) => "fireblocks-receipt:" + SolanaReceiptProof.Mainnet + ":" + signature;

    private sealed class ReceiptLease(FireblocksDbContext context, IDbContextTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    public async Task<bool> HasReceiptAuthorizationAsync(FlowPaymentAttempt attempt, FlowSettlementEvidence evidence,
        SolanaReceiptProof proof, CancellationToken cancellationToken = default)
    {
        if (!proof.Matches(attempt, evidence)) return false;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var current = await context.PaymentAttempts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == attempt.Id && a.StoreId == attempt.StoreId, cancellationToken);
        var serialized = JsonSerializer.Serialize(proof);
        return current is not null && current.State == FlowAttemptState.Created &&
            SolanaReceiptRequest.BindingFor(current) == SolanaReceiptRequest.BindingFor(attempt) &&
            current.SettlementTransactionId == evidence.TransactionId && current.SettlementAmountAtomic == evidence.AmountAtomic &&
            current.SettlementAmount == evidence.TokenAmount && current.RiskStatus == "cleared" &&
            current.ProviderStatus is not ("cancelled" or "failed" or "abandoned") &&
            current.VerificationState == ReceiptVerificationState.Verified &&
            current.ReceiptProof == serialized &&
            !await context.PaymentAttempts.AnyAsync(a => a.Id != attempt.Id &&
                (a.SettlementTransactionId == evidence.TransactionId || a.ReportedSignature == evidence.TransactionId), cancellationToken) &&
            await context.ReceiptClaims.AnyAsync(c => c.Network == SolanaReceiptProof.Mainnet && c.Signature == evidence.TransactionId &&
                c.AttemptId == attempt.Id && c.Proof == serialized, cancellationToken);
    }

    private static bool EquivalentProof(string serialized, SolanaReceiptProof proof, FlowPaymentAttempt attempt, FlowSettlementEvidence evidence)
    {
        try { return JsonSerializer.Deserialize<SolanaReceiptProof>(serialized)?.EquivalentTo(proof, attempt, evidence) == true; }
        catch (JsonException) { return false; }
    }

    private static bool Current(FlowPaymentAttempt? current, FlowPaymentAttempt supplied) => current is not null &&
        current.State == FlowAttemptState.Created && current.VerificationRevision == supplied.VerificationRevision &&
        SolanaReceiptRequest.BindingFor(current) == SolanaReceiptRequest.BindingFor(supplied);

    public static bool TryProfile(FlowPaymentAttempt attempt, out FireblocksStoreConfig profile, out string destination)
    {
        profile = null!; destination = "";
        try
        {
            var request = JsonSerializer.Deserialize<FlowPaymentLinkRequest>(attempt.CreationRequest);
            if (request is null || !FlowPaymentRequestFactory.TryGetProfile(request, out profile) ||
                request.DestinationConfig.Destinations is not [{ } recipient]) return false;
            destination = recipient.Identifier;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static void ApplyObservation(FlowPaymentAttempt attempt, SolanaReceiptObservation observation, string? reportedAmount, DateTimeOffset now)
    {
        if (attempt.VerificationState != observation.State || attempt.VerificationReason != observation.Reason ||
            attempt.ReportedAmountAtomic != reportedAmount || attempt.VerifiedAmountAtomic != observation.VerifiedAmountAtomic)
            attempt.VerificationRevision++;
        attempt.VerificationState = observation.State;
        attempt.VerificationReason = observation.Reason;
        attempt.VerificationObservedAt = now;
        attempt.ReportedAmountAtomic = reportedAmount;
        attempt.VerifiedAmountAtomic = observation.VerifiedAmountAtomic;
        var normalProgress = observation.State == ReceiptVerificationState.Pending && observation.Reason is ReceiptReason.AwaitingProvider or ReceiptReason.ProviderTerminal;
        attempt.VerificationFailures = observation.State == ReceiptVerificationState.Verified || normalProgress ? 0 : Math.Min(10, attempt.VerificationFailures + 1);
        attempt.VerificationRetryAt = observation.State == ReceiptVerificationState.Verified || observation.Reason == ReceiptReason.ProviderTerminal ? null :
            now.AddMinutes(normalProgress ? 1 : observation.State == ReceiptVerificationState.Held ? 15 : Math.Min(15, 1 << (attempt.VerificationFailures - 1)));
    }

    private static void CopyVerification(FlowPaymentAttempt current, FlowPaymentAttempt attempt)
    {
        attempt.VerificationState = current.VerificationState; attempt.VerificationReason = current.VerificationReason;
        attempt.VerificationRevision = current.VerificationRevision; attempt.VerificationObservedAt = current.VerificationObservedAt;
        attempt.ReportedAmountAtomic = current.ReportedAmountAtomic; attempt.VerifiedAmountAtomic = current.VerifiedAmountAtomic;
        attempt.ReportedSignature = current.ReportedSignature;
        attempt.ReceiptProof = current.ReceiptProof; attempt.VerificationRetryAt = current.VerificationRetryAt;
        attempt.VerificationFailures = current.VerificationFailures;
    }

    public async Task FinalizeSettlementAsync(
        FlowPaymentAttempt attempt,
        CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await context.PaymentAttempts
            .Where(a => a.Id == attempt.Id && a.State == FlowAttemptState.Created &&
                a.SettlementTransactionId == attempt.SettlementTransactionId &&
                a.SettlementAmountAtomic == attempt.SettlementAmountAtomic &&
                a.SettlementAmount == attempt.SettlementAmount)
            .ExecuteUpdateAsync(update => update
                .SetProperty(a => a.State, attempt.State)
                .SetProperty(a => a.LastReconciledAt, attempt.LastReconciledAt)
                .SetProperty(a => a.ProviderStatus, attempt.ProviderStatus)
                .SetProperty(a => a.RiskStatus, attempt.RiskStatus)
                .SetProperty(a => a.Error, attempt.Error), cancellationToken);
    }

    public async Task<bool> AddWebhookEventAsync(
        FlowWebhookEvent webhookEvent,
        CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        if (await context.WebhookEvents.AsNoTracking()
            .AnyAsync(e => e.Id == webhookEvent.Id, cancellationToken))
            return false;
        context.WebhookEvents.Add(webhookEvent);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            if (await context.WebhookEvents.AsNoTracking()
                .AnyAsync(e => e.Id == webhookEvent.Id, cancellationToken))
                return false;
            throw;
        }
    }
}
