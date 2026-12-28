using System.Text.Json;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Flow;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.Fireblocks.Data;

public interface IFlowPaymentAttemptRepository
{
    Task<FlowPaymentAttempt?> GetLatestAsync(string storeId, string invoiceId, CancellationToken cancellationToken = default);
    Task<FlowPaymentAttempt?> GetByFlowIdAsync(string storeId, string flowId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FlowPaymentAttempt>> ListAsync(string storeId, string invoiceId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FlowPaymentAttempt>> ListOutstandingAsync(int limit, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ListSettledInvoiceIdsAsync(CancellationToken cancellationToken = default);
    Task AddAsync(FlowPaymentAttempt attempt, CancellationToken cancellationToken = default);
    Task UpdateAsync(FlowPaymentAttempt attempt, CancellationToken cancellationToken = default);
    Task UpdateReconciliationDiagnosticAsync(FlowPaymentAttempt attempt, CancellationToken cancellationToken = default);
    Task UpdateReconciliationTerminalAsync(FlowPaymentAttempt attempt, CancellationToken cancellationToken = default);
    Task<bool> RegisterReceiptCandidateAsync(FlowPaymentAttempt attempt, FlowSettlementEvidence evidence, DateTimeOffset observedAt, CancellationToken cancellationToken = default);
    Task<bool> ObserveReceiptAsync(FlowPaymentAttempt attempt, SolanaReceiptObservation observation, string? reportedAmount, DateTimeOffset observedAt, CancellationToken cancellationToken = default);
    Task<bool> ReserveSettlementAsync(FlowPaymentAttempt attempt, SolanaReceiptProof? proof, CancellationToken cancellationToken = default);
    Task<bool> HasReceiptAuthorizationAsync(FlowPaymentAttempt attempt, FlowSettlementEvidence evidence, SolanaReceiptProof proof, CancellationToken cancellationToken = default);
    Task FinalizeSettlementAsync(FlowPaymentAttempt attempt, CancellationToken cancellationToken = default);
    Task<bool> AddWebhookEventAsync(FlowWebhookEvent webhookEvent, CancellationToken cancellationToken = default);
}

public sealed class FlowPaymentAttemptRepository(IDbContextFactory<FireblocksDbContext> contextFactory)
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
        CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = context.PaymentAttempts.AsNoTracking()
            .Where(a => a.FlowId != null && a.State == FlowAttemptState.Created);
        if (context.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            // SQLite is a test-only provider and cannot ORDER BY DateTimeOffset.
            var outstanding = await query.ToArrayAsync(cancellationToken);
            return outstanding.OrderBy(a => a.LastReconciledAt ?? a.CreatedAt).Take(limit).ToArray();
        }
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
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await context.PaymentAttempts
            .Where(a => a.Id == attempt.Id && a.State == FlowAttemptState.Created)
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
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await context.PaymentAttempts
            .Where(a => a.Id == attempt.Id && a.State == FlowAttemptState.Created &&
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
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var current = await context.PaymentAttempts.SingleOrDefaultAsync(a => a.Id == attempt.Id && a.StoreId == attempt.StoreId, cancellationToken);
        if (!Current(current, attempt)) return false;
        if (current!.ReportedSignature != evidence.TransactionId || current.ReportedAmountAtomic != evidence.AmountAtomic)
        {
            current.VerificationRevision++;
            current.VerificationState = ReceiptVerificationState.Pending;
            current.VerificationReason = ReceiptReason.AwaitingProvider;
            current.ReportedAmountAtomic = evidence.AmountAtomic;
            current.VerifiedAmountAtomic = null;
            current.VerificationObservedAt = observedAt;
            current.VerificationRetryAt = null;
            current.VerificationFailures = 0;
            current.ReportedSignature = evidence.TransactionId;
        }
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException) { return false; }
        CopyVerification(current, attempt);
        return true;
    }

    public async Task<bool> ObserveReceiptAsync(FlowPaymentAttempt attempt, SolanaReceiptObservation observation,
        string? reportedAmount, DateTimeOffset observedAt, CancellationToken cancellationToken = default)
    {
        // Verified is committed only together with the signature claim/reservation.
        if (observation.State == ReceiptVerificationState.Verified) return false;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var current = await context.PaymentAttempts.SingleOrDefaultAsync(a => a.Id == attempt.Id && a.StoreId == attempt.StoreId, cancellationToken);
        if (!Current(current, attempt)) return false;
        ApplyObservation(current!, observation, reportedAmount, observedAt);
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException) { return false; }
        CopyVerification(current!, attempt);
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
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var current = await context.PaymentAttempts.SingleOrDefaultAsync(a => a.Id == attempt.Id && a.StoreId == attempt.StoreId, cancellationToken);
        if (!Current(current, attempt) ||
            current!.SettlementTransactionId is { } signature && signature != attempt.SettlementTransactionId ||
            current!.SettlementAmountAtomic is { } amount && amount != attempt.SettlementAmountAtomic ||
            current!.SettlementAmount is { } units && units != attempt.SettlementAmount) return false;
        if (!profile.UseBaseSepoliaTestnet)
        {
            // Includes historical and pre-upgrade claims. Never pick an arbitrary
            // winner when legacy records already contain competing references.
            if (await context.PaymentAttempts.AnyAsync(a => a.Id != attempt.Id &&
                (a.SettlementTransactionId == attempt.SettlementTransactionId || a.ReportedSignature == attempt.SettlementTransactionId), cancellationToken)) return false;
            var serialized = JsonSerializer.Serialize(proof);
            var claim = await context.ReceiptClaims.SingleOrDefaultAsync(c => c.Network == SolanaReceiptProof.Mainnet &&
                c.Signature == attempt.SettlementTransactionId, cancellationToken);
            if (claim is null)
            {
                claim = new FlowReceiptClaim { Network = SolanaReceiptProof.Mainnet,
                    Signature = attempt.SettlementTransactionId, AttemptId = attempt.Id, Proof = serialized };
                context.ReceiptClaims.Add(claim);
            }
            else if (claim.AttemptId != attempt.Id || claim.Proof is { } oldProof && oldProof != serialized) return false;
            claim.Proof = serialized;
            current.ReceiptProof = serialized;
            ApplyObservation(current, new(ReceiptVerificationState.Verified, ReceiptReason.FinalizedReceipt, proof!.AmountAtomic, proof),
                attempt.SettlementAmountAtomic, attempt.LastReconciledAt ?? DateTimeOffset.UtcNow);
        }
        current.SettlementTransactionId = attempt.SettlementTransactionId;
        current.SettlementAmountAtomic = attempt.SettlementAmountAtomic;
        current.SettlementAmount = attempt.SettlementAmount;
        current.SettlementCompletedAt = attempt.SettlementCompletedAt;
        current.LastReconciledAt = attempt.LastReconciledAt;
        current.ProviderStatus = attempt.ProviderStatus;
        current.RiskStatus = attempt.RiskStatus;
        current.Error = attempt.Error;
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException) { return false; } // uniqueness/concurrency fails closed; ordinary reconciliation retries
        CopyVerification(current, attempt);
        return true;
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
        attempt.VerificationFailures = observation.State == ReceiptVerificationState.Verified ? 0 : Math.Min(10, attempt.VerificationFailures + 1);
        attempt.VerificationRetryAt = observation.State == ReceiptVerificationState.Verified ? null :
            now.AddMinutes(observation.State == ReceiptVerificationState.Held ? 15 : Math.Min(15, 1 << (attempt.VerificationFailures - 1)));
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
