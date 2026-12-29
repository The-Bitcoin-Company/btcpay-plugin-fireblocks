using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Payments;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Fireblocks.Flow;

public sealed class FlowReconciliationService(
    IFlowPaymentAttemptRepository repository,
    IFlowStoreConfigurationProvider configurations,
    IFlowApiClient client,
    IFlowPaymentRecorder paymentRecorder,
    TimeProvider timeProvider,
    ILogger<FlowReconciliationService> logger,
    IFireblocksStoreGuard? storeGuard = null,
    ISolanaReceiptVerifier? receiptVerifier = null) : IFlowReconciliationService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _attemptLocks = new(StringComparer.Ordinal);

    public async Task ReconcileAsync(string storeId, string flowId, CancellationToken cancellationToken = default)
    {
        // Admission precedes the attempt semaphore. Reset may borrow its exclusive
        // UI lease while polling holds compatible shared leases on other stores.
        await using var lease = storeGuard is null ? null : await storeGuard.LockAsync(storeId, cancellationToken);
        var attempt = await repository.GetByFlowIdAsync(storeId, flowId, cancellationToken);
        if (attempt is null || attempt.State != FlowAttemptState.Created)
            return;
        var attemptLock = _attemptLocks.GetOrAdd(attempt.Id, _ => new SemaphoreSlim(1, 1));
        await attemptLock.WaitAsync(cancellationToken);
        try
        {
            // Re-read after taking the local lock; another notification may have
            // completed this attempt while this caller was waiting.
            attempt = await repository.GetByFlowIdAsync(storeId, flowId, cancellationToken);
            if (attempt is null || attempt.State != FlowAttemptState.Created)
                return;
            await ReconcileAttemptAsync(attempt, cancellationToken);
        }
        finally
        {
            attemptLock.Release();
        }
    }

    public async Task ReconcileOutstandingAsync(CancellationToken cancellationToken = default)
    {
        var attempts = await repository.ListOutstandingAsync(500, cancellationToken, timeProvider.GetUtcNow());
        foreach (var attempt in attempts)
        {
            if (attempt.VerificationRetryAt > timeProvider.GetUtcNow()) continue;
            try
            {
                await ReconcileAsync(attempt.StoreId, attempt.FlowId!, cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Do not expose provider response/exception text in application logs.
                // The attempt's redacted diagnostic is available in the plugin schema.
                logger.LogWarning(
                    "Flow reconciliation failed for store {StoreId}, invoice {InvoiceId}, and flow {FlowId}; it will be retried",
                    attempt.StoreId, attempt.InvoiceId, attempt.FlowId);
            }
        }
    }

    private async Task ReconcileAttemptAsync(FlowPaymentAttempt attempt, CancellationToken cancellationToken)
    {
        var config = await configurations.GetAsync(attempt.StoreId, cancellationToken);
        if (config is null || string.IsNullOrWhiteSpace(config.ApiCredential))
        {
            await SaveDiagnosticAsync(attempt, "Flow store configuration is unavailable; settlement remains unaccounted.", null, cancellationToken);
            return;
        }

        // Credentials come from current server-side store configuration, but the
        // endpoint/environment always come from the immutable attempt binding.
        var apiConfig = new FireblocksStoreConfig
        {
            ApiEndpoint = attempt.ApiEndpoint,
            EnvironmentId = attempt.EnvironmentId,
            ApiCredential = config.ApiCredential,
            WebhookSecret = config.WebhookSecret
        };
        FlowSnapshot snapshot;
        try
        {
            snapshot = await client.GetFlowAsync(apiConfig, attempt.FlowId!, cancellationToken);
        }
        catch (FlowApiException exception)
        {
            await SaveDiagnosticAsync(attempt, exception.Message, config, cancellationToken);
            return;
        }

        attempt.LastReconciledAt = timeProvider.GetUtcNow();
        attempt.ProviderStatus = SafeStatus(snapshot.Status, config);
        attempt.RiskStatus = SafeStatus(snapshot.Risk?.Status, config);
        attempt.Error = null;

        var bindingError = ValidateBinding(attempt, snapshot);
        // A reported destination signature is settlement evidence before a proof
        // or reservation exists. Lifecycle regressions cannot erase that evidence
        // or retire its reconciliation, including an existing overpayment hold.
        if (attempt.ReportedSignature is not null &&
            (snapshot.Settlement?.Status != "completed" || snapshot.Execution?.Status != "source_confirmed" ||
             snapshot.Status is "cancelled" or "failed" or "abandoned"))
        {
            attempt.Error = bindingError ?? "Provider lifecycle contradicts previously reported settlement; existing receipt evidence requires review.";
            await SaveUnverifiedAsync(attempt, new(ReceiptVerificationState.Held,
                attempt.VerificationState == ReceiptVerificationState.Held ? attempt.VerificationReason : ReceiptReason.ProviderEvidenceHeld,
                attempt.VerifiedAmountAtomic), attempt.ReportedAmountAtomic, cancellationToken);
            return;
        }
        if (bindingError is not null)
        {
            attempt.Error = bindingError;
            await SaveUnverifiedAsync(attempt, new(ReceiptVerificationState.Held, ReceiptReason.BindingChanged), Reported(snapshot), cancellationToken);
            return;
        }
        if (snapshot.Status is "cancelled" or "expired" or "failed" &&
            snapshot.Execution?.Status == snapshot.Status && snapshot.Settlement?.Status == "none" &&
            !HasPaymentEvidence(snapshot) && OriginalConfigurationMatches(attempt, snapshot) &&
            attempt.ReportedSignature is null && attempt.SettlementTransactionId is null && attempt.SettlementAmountAtomic is null &&
            attempt.SettlementAmount is null && attempt.SettlementCompletedAt is null)
        {
            attempt.State = snapshot.Status == "failed" ? FlowAttemptState.Failed : FlowAttemptState.Cancelled;
            attempt.Error = "Provider confirmed terminal execution without reported payment or settlement. Late deposits still require manual accounting.";
            await SaveUnverifiedAsync(attempt, new(ReceiptVerificationState.Pending, ReceiptReason.ProviderTerminal), Reported(snapshot), cancellationToken);
            await repository.UpdateReconciliationTerminalAsync(attempt, cancellationToken);
            // Concurrent candidate registration or reservation still prevents a terminal transition.
            await repository.UpdateReconciliationDiagnosticAsync(attempt, cancellationToken);
            return;
        }
        if (snapshot.Status is "cancelled" or "failed" or "abandoned" ||
            snapshot.Status == "expired" && snapshot.Execution?.Status != "source_confirmed")
        {
            attempt.Error = PaymentDiagnostic(snapshot);
            await SaveUnverifiedAsync(attempt, new(ReceiptVerificationState.Held, ReceiptReason.ProviderEvidenceHeld), Reported(snapshot), cancellationToken);
            return;
        }

        var (evidence, error) = ValidateSettlement(attempt, snapshot, config);
        if (error is not null || evidence is null)
        {
            attempt.Error = error is null
                ? HasPaymentEvidence(snapshot) ? PaymentDiagnostic(snapshot, progress: true) : null
                : PaymentDiagnostic(snapshot) + " " + error;
            await SaveUnverifiedAsync(attempt, error is null
                ? new(ReceiptVerificationState.Pending, ReceiptReason.AwaitingProvider)
                : new(ReceiptVerificationState.Held, ReceiptReason.ProviderEvidenceHeld), Reported(snapshot), cancellationToken);
            return;
        }

        SolanaReceiptProof? proof = null;
        if (FlowPaymentAttemptRepository.TryProfile(attempt, out var profile, out _) && !profile.UseBaseSepoliaTestnet)
        {
            if (!await repository.RegisterReceiptCandidateAsync(attempt, evidence, timeProvider.GetUtcNow(), cancellationToken)) return;
            var receiptRequest = SolanaReceiptRequest.Create(attempt, evidence);
            var observation = receiptVerifier is null
                ? new SolanaReceiptObservation(ReceiptVerificationState.Pending, ReceiptReason.ConfigurationMissing)
                : await receiptVerifier.VerifyAsync(receiptRequest, cancellationToken);
            proof = observation.Proof;
            if (proof is not null && proof.Request.Matches(attempt, evidence) &&
                BigInteger.TryParse(proof.Gross, NumberStyles.None, CultureInfo.InvariantCulture, out var gross) &&
                receiptRequest.RequiresOverpaymentReview(gross))
                observation = new(ReceiptVerificationState.Held, ReceiptReason.OverpaymentReview, proof.Gross);
            if (observation.State != ReceiptVerificationState.Verified || proof is null || !proof.Matches(attempt, evidence))
            {
                attempt.Error = "Settlement receipt is not verified; reconciliation or operator review is required.";
                await SaveUnverifiedAsync(attempt, observation.State == ReceiptVerificationState.Verified
                    ? new(ReceiptVerificationState.Held, ReceiptReason.BindingChanged) : observation,
                    evidence.AmountAtomic, cancellationToken);
                return;
            }
            // Never backdate a late on-chain arrival using a provider timestamp.
            if (proof.BlockTime > evidence.ReceivedAt) evidence = evidence with { ReceivedAt = proof.BlockTime };
        }

        // Reserve one transaction and amount for this Flow before calling BTCPay.
        // A crash after AddPayment is safe: the same evidence may be retried, while
        // changed evidence or a second transaction can never be credited to this attempt.
        attempt.SettlementTransactionId = evidence.TransactionId;
        attempt.SettlementAmountAtomic = evidence.AmountAtomic;
        attempt.SettlementAmount = evidence.TokenAmount;
        attempt.SettlementCompletedAt = evidence.CompletedAt;
        if (!await repository.ReserveSettlementAsync(attempt, proof, cancellationToken))
        {
            attempt.Error = "Settlement reservation conflicts with current evidence or terminal state; recovery remains scheduled.";
            await SaveUnverifiedAsync(attempt, new(ReceiptVerificationState.Held, ReceiptReason.SignatureConflict), evidence.AmountAtomic, CancellationToken.None);
            return;
        }

        var result = await paymentRecorder.RecordAsync(attempt, evidence, proof, cancellationToken);
        if (result is FlowPaymentRecordResult.Recorded or FlowPaymentRecordResult.AlreadyRecorded)
        {
            attempt.State = FlowAttemptState.Settled;
            attempt.Error = null;
        }
        else
        {
            attempt.Error = "BTCPay rejected or could not bind the settlement payment; no invoice credit was confirmed.";
        }
        await repository.FinalizeSettlementAsync(attempt, CancellationToken.None);
    }

    private async Task SaveDiagnosticAsync(
        FlowPaymentAttempt attempt,
        string error,
        FireblocksStoreConfig? config,
        CancellationToken cancellationToken)
    {
        attempt.LastReconciledAt = timeProvider.GetUtcNow();
        attempt.Error = FlowApiClient.RedactSecrets(error, config?.ApiCredential, config?.WebhookSecret);
        await SaveUnverifiedAsync(attempt, new(ReceiptVerificationState.Pending, ReceiptReason.ProviderUnavailable), null, cancellationToken);
    }

    private async Task SaveUnverifiedAsync(FlowPaymentAttempt attempt, SolanaReceiptObservation observation,
        string? reportedAmount, CancellationToken ct)
    {
        if (!FlowPaymentAttemptRepository.TryProfile(attempt, out var profile, out _) || !profile.UseBaseSepoliaTestnet)
            await repository.ObserveReceiptAsync(attempt, observation, reportedAmount, timeProvider.GetUtcNow(), ct);
        await repository.UpdateReconciliationDiagnosticAsync(attempt, ct);
    }

    private static string? Reported(FlowSnapshot snapshot)
    {
        var supplied = snapshot.Settlement?.AmountAtomic;
        if (supplied is { Length: > 0 and <= 78 } &&
            BigInteger.TryParse(supplied, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var units))
            return units.ToString(CultureInfo.InvariantCulture);
        var reported = snapshot.Settlement?.Amount;
        if (reported is not { Length: > 0 and <= 64 } || !decimal.TryParse(reported,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) ||
            ((decimal.GetBits(amount)[3] & 0x00FF0000) >> 16) > 6) return null;
        try { return (amount * 1_000_000m).ToString("0", CultureInfo.InvariantCulture); }
        catch (OverflowException) { return null; }
    }

    private static string? ValidateBinding(FlowPaymentAttempt attempt, FlowSnapshot snapshot)
    {
        if (!string.Equals(snapshot.Id, attempt.FlowId, StringComparison.Ordinal))
            return "Authoritative Flow ID does not match the stored attempt; settlement remains unaccounted.";
        if (!string.Equals(snapshot.EnvironmentId, attempt.EnvironmentId, StringComparison.Ordinal))
            return "Flow environment does not match the stored attempt; settlement remains unaccounted.";
        if (!string.Equals(snapshot.Mode, "payment", StringComparison.OrdinalIgnoreCase))
            return "Authoritative Flow is not in payment mode; settlement remains unaccounted.";
        if (snapshot.Memo is null ||
            !string.Equals(snapshot.Memo.InvoiceId, attempt.InvoiceId, StringComparison.Ordinal) ||
            !string.Equals(snapshot.Memo.PaymentAttemptId, attempt.Id, StringComparison.Ordinal))
            return "Flow invoice/attempt correlation does not match the stored binding; settlement remains unaccounted.";
        return null;
    }

    private static (FlowSettlementEvidence? Evidence, string? Error) ValidateSettlement(
        FlowPaymentAttempt attempt,
        FlowSnapshot snapshot,
        FireblocksStoreConfig config)
    {
        if (!TryReadCreationRequest(attempt, out var request) ||
            !FlowPaymentRequestFactory.TryGetProfile(request, out var profile) ||
            !SettlementConfigEquals(request.SettlementConfig, snapshot.SettlementConfig) ||
            !DestinationConfigEquals(request.DestinationConfig, snapshot.DestinationConfig))
            return (null, "Flow settlement or destination configuration differs from the immutable creation request.");
        if (snapshot.Risk?.Status is "blocked" or "review")
            return (null, "Flow risk is blocked or under review; settlement remains unaccounted.");
        // Documented progress is ordinary polling, not a proof failure. Completion
        // with an earlier/unknown execution axis remains a contradiction below.
        if (snapshot.Execution?.Status is "initiated" or "source_attached" or "quoted" or "signing" or "broadcasted" or "source_detected" or "source_confirmed" &&
            snapshot.Settlement?.Status is "none" or "settling" or "routing" or "bridging" or "swapping" &&
            snapshot.Risk?.Status is null or "unknown" or "pending" or "cleared")
            return attempt.SettlementTransactionId is null ? (null, null) :
                (null, "Previously reserved settlement is contradicted by provider progress state.");
        // Only the documented successful execution state can authorize credit.
        // Missing, contradictory, or newly introduced execution states fail closed.
        if (!string.Equals(snapshot.Execution?.Status, "source_confirmed", StringComparison.Ordinal))
            return (null, "Flow execution is not source_confirmed; settlement remains unaccounted.");
        if (!string.Equals(snapshot.Settlement?.Status, "completed", StringComparison.Ordinal))
            return (null, "Flow settlement/risk state is unknown or contradictory; settlement remains unaccounted.");
        if (snapshot.Risk?.Status is not "cleared" || !config.GetAcceptedRiskStates().Contains("cleared"))
            return (null, "Flow risk is missing, held, under review, or not accepted by store policy.");

        var settlement = snapshot.Settlement!;
        var expectedDestination = request.DestinationConfig.Destinations[0];
        // Metadata is optional in the authenticated API. Only this fixed canonical
        // test asset may supply absent metadata; supplied contradictions still fail.
        var canonicalTestUsdc = profile.UseBaseSepoliaTestnet &&
            settlement.ChainName == "EVM" && settlement.ChainId == FireblocksStoreConfig.BaseSepoliaChainId &&
            FireblocksStoreConfig.AddressEquals("EVM", settlement.TokenAddress, FireblocksStoreConfig.BaseSepoliaUsdc);
        var symbol = settlement.Symbol ?? (canonicalTestUsdc ? FireblocksStoreConfig.UsdcSymbol : null);
        var decimals = settlement.TokenDecimals ?? (canonicalTestUsdc ? FireblocksStoreConfig.UsdcDecimals : (int?)null);
        // Static field names/statuses only. Provider strings may contain secrets or
        // payer capabilities, so never echo expected/actual values in diagnostics.
        var mismatches = new List<string>();
        void Check(string field, bool present, bool matches)
        {
            if (!matches) mismatches.Add($"{field} ({(present ? "mismatch" : "missing")})");
        }
        Check("chain family", !string.IsNullOrEmpty(settlement.ChainName),
            string.Equals(settlement.ChainName, profile.ChainName, StringComparison.Ordinal));
        Check("chain ID", !string.IsNullOrEmpty(settlement.ChainId),
            string.Equals(settlement.ChainId, profile.ChainId, StringComparison.Ordinal));
        Check("token address", !string.IsNullOrEmpty(settlement.TokenAddress),
            FireblocksStoreConfig.AddressEquals(profile.ChainName, settlement.TokenAddress, profile.TokenAddress));
        Check("symbol", !string.IsNullOrEmpty(symbol),
            string.Equals(symbol, FireblocksStoreConfig.UsdcSymbol, StringComparison.Ordinal));
        Check("decimals", decimals.HasValue,
            decimals == FireblocksStoreConfig.UsdcDecimals);
        Check("recipient", !string.IsNullOrEmpty(settlement.Destination),
            FireblocksStoreConfig.AddressEquals(profile.ChainName, settlement.Destination, expectedDestination.Identifier));
        if (mismatches.Count != 0)
            return (null, $"Settlement profile mismatch: {string.Join(", ", mismatches)}.");
        if (settlement.TransactionId is not { Length: > 0 and <= 128 } transactionId ||
            transactionId.Any(char.IsControl))
            return (null, "Completed settlement has no usable transaction evidence.");
        if (!TryParseAmount(settlement.Amount, settlement.AmountAtomic, out var tokenAmount, out var amountAtomic))
            return (null, "Completed settlement amount is missing, inconsistent, non-positive, or has more than six decimals.");

        decimal? creditedUsd = null;
        if (profile.UseBaseSepoliaTestnet)
        {
            var usdError = ValidateUsdPayment(attempt, request, snapshot, amountAtomic);
            if (usdError is not null) return (null, usdError);
            creditedUsd = attempt.RequestedUsd;
        }

        return (new FlowSettlementEvidence(
            transactionId,
            settlement.Amount!,
            amountAtomic,
            tokenAmount,
            settlement.CompletedAt ?? attempt.LastReconciledAt ?? DateTimeOffset.UtcNow,
            settlement.Destination!,
            settlement.CompletedAt,
            creditedUsd), null);
    }

    private static string? ValidateUsdPayment(FlowPaymentAttempt attempt, FlowPaymentLinkRequest request,
        FlowSnapshot snapshot, string deliveredAtomic)
    {
        if (request.Currency != "USD" || snapshot.Currency != "USD" ||
            !TryUsd(request.Amount, out var requested) || requested != attempt.RequestedUsd ||
            !TryUsd(snapshot.RequestedAmount, out var confirmed) || confirmed != requested)
            return "Authenticated USD amount/currency does not match the immutable invoice request.";
        var quote = snapshot.Quote;
        if (quote is null || snapshot.QuoteVersion is not > 0 || quote.Version != snapshot.QuoteVersion)
            return "USD payment requires a current, version-matched authoritative quote.";
        // Quote asset labels are optional. The request has exactly one fixed
        // settlement and delivered identity was already verified above; reject any
        // supplied contradiction rather than assuming an absent label is another asset.
        if ((quote.ToChainName is { } family && family != "EVM") ||
            (quote.ToChainId is { } chain && chain != FireblocksStoreConfig.BaseSepoliaChainId) ||
            (quote.ToToken is { } token && !FireblocksStoreConfig.AddressEquals("EVM", token, FireblocksStoreConfig.BaseSepoliaUsdc)) ||
            (quote.ToTokenInfo?.Symbol is { } symbol && symbol != FireblocksStoreConfig.UsdcSymbol) ||
            (quote.ToTokenInfo?.Decimals is { } decimals && decimals != FireblocksStoreConfig.UsdcDecimals))
            return "USD payment quote asset or metadata differs from the original Base Sepolia profile.";
        if (!TryAtomic(quote.ToAmount, out var target))
            return "USD payment quote has no positive exact atomic delivery target.";
        if (!TryAtomic(deliveredAtomic, out var delivered) || delivered < target)
            return "Delivered token amount is below the authoritative USD payment quote; no invoice credit is authorized.";
        // No webhook/USD estimate, arbitrary tolerance, or 1:1 token assumption.
        // A bound, completed payment satisfying its quote credits the requested USD.
        return null;
    }

    private static bool TryUsd(string? value, out decimal amount) =>
        decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount) && amount > 0m;

    private static bool TryAtomic(string? value, out BigInteger amount)
    {
        amount = default;
        return value is { Length: > 0 and <= 28 } &&
            BigInteger.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out amount) && amount > 0;
    }

    private static bool HasPaymentEvidence(FlowSnapshot snapshot) => snapshot.PaymentEvidenceReported ||
        snapshot.Execution?.Status is "broadcasted" or "source_detected" or "source_confirmed" ||
        snapshot.Settlement?.TransactionId is not null || snapshot.Settlement?.AmountAtomic is not null ||
        snapshot.Settlement?.Amount is not null || snapshot.Settlement?.CompletedAt is not null;

    private static string PaymentDiagnostic(FlowSnapshot snapshot, bool progress = false)
    {
        // Only allow known vocabulary into UI diagnostics; never echo provider text.
        var execution = snapshot.Execution?.Status is "initiated" or "source_attached" or "quoted" or "signing" or
            "broadcasted" or "source_detected" or "source_confirmed" or "cancelled" or "expired" or "failed"
            ? snapshot.Execution.Status : "unknown";
        var settlement = snapshot.Settlement?.Status is "none" or "settling" or "routing" or "bridging" or "swapping" or "completed" or "failed"
            ? snapshot.Settlement.Status : "unknown";
        return $"Provider evidence: execution {execution}; settlement {settlement}; payment evidence reported: {(HasPaymentEvidence(snapshot) ? "yes" : "not established")}. " +
            (progress ? "Normal settlement progress; awaiting completion." : "Still unresolved; reconcile or review the guarded reset override.");
    }

    private static bool OriginalConfigurationMatches(FlowPaymentAttempt attempt, FlowSnapshot snapshot) =>
        TryReadCreationRequest(attempt, out var request) && FlowPaymentRequestFactory.TryGetProfile(request, out _) &&
        SettlementConfigEquals(request.SettlementConfig, snapshot.SettlementConfig) &&
        DestinationConfigEquals(request.DestinationConfig, snapshot.DestinationConfig);

    private static bool TryReadCreationRequest(FlowPaymentAttempt attempt, out FlowPaymentLinkRequest request)
    {
        try
        {
            request = JsonSerializer.Deserialize<FlowPaymentLinkRequest>(attempt.CreationRequest, JsonOptions)!;
            return request?.SettlementConfig?.Settlements is { Length: 1 } &&
                request?.DestinationConfig?.Destinations is { Length: 1 };
        }
        catch (JsonException)
        {
            request = null!;
            return false;
        }
    }

    private static bool SettlementConfigEquals(FlowSettlementConfig? expected, FlowSettlementConfig? actual) =>
        expected?.Strategy == actual?.Strategy &&
        expected?.Settlements is [{ } left] && actual?.Settlements is [{ } right] &&
        left.ChainName == right.ChainName && left.ChainId == right.ChainId &&
        left.Symbol == right.Symbol && FireblocksStoreConfig.AddressEquals(left.ChainName, left.TokenAddress, right.TokenAddress) &&
        left.TokenDecimals == right.TokenDecimals;

    private static bool DestinationConfigEquals(FlowDestinationConfig? expected, FlowDestinationConfig? actual) =>
        expected?.Destinations is [{ } left] && actual?.Destinations is [{ } right] &&
        left.ChainName == right.ChainName && left.Type == right.Type && FireblocksStoreConfig.AddressEquals(left.ChainName, left.Identifier, right.Identifier);

    private static bool TryParseAmount(
        string? rawAmount,
        string? rawAtomic,
        out decimal tokenAmount,
        out string atomic)
    {
        tokenAmount = 0m;
        atomic = string.Empty;
        if (rawAmount is not { Length: > 0 and <= 64 } ||
            !decimal.TryParse(rawAmount, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out tokenAmount) || tokenAmount <= 0m)
            return false;
        var scale = (decimal.GetBits(tokenAmount)[3] & 0x00FF0000) >> 16;
        if (scale > FireblocksStoreConfig.UsdcDecimals)
            return false;
        try
        {
            var atomicDecimal = tokenAmount * 1_000_000m;
            if (decimal.Truncate(atomicDecimal) != atomicDecimal)
                return false;
            atomic = atomicDecimal.ToString("0", CultureInfo.InvariantCulture);
            if (rawAtomic is not null &&
                (!BigInteger.TryParse(rawAtomic, NumberStyles.None, CultureInfo.InvariantCulture, out var suppliedAtomic) ||
                 suppliedAtomic != BigInteger.Parse(atomic, CultureInfo.InvariantCulture)))
                return false;
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static string? SafeStatus(string? status, FireblocksStoreConfig config)
    {
        if (status is null)
            return null;
        var safe = FlowApiClient.Redact(FlowApiClient.Redact(status, config.ApiCredential), config.WebhookSecret);
        return safe.Length <= 64 ? safe : safe[..64];
    }
}
