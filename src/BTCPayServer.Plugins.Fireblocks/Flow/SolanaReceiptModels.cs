using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BTCPayServer.Plugins.Fireblocks.Data;

namespace BTCPayServer.Plugins.Fireblocks.Flow;

public enum ReceiptVerificationState { Pending, Held, Verified }

// Closed vocabulary only: never persist an RPC error, URL or provider payload.
public enum ReceiptReason
{
    AwaitingProvider, ConfigurationMissing, ConfigurationInvalid, RpcUnavailable, NotFinalized,
    InvalidSignature, WrongNetwork, UnsupportedTransaction, FailedTransaction, IncompleteMetadata,
    StaleTransaction, UncertainTime, UnsupportedDestination, AtaCreationUnsupported,
    WrongAssetOrOwner, AmbiguousMovements, AmountMismatch, BindingChanged, SignatureConflict, FinalizedReceipt
}

public sealed record SolanaReceiptRequest(string AttemptId, string Binding, string Signature,
    string Destination, string AmountAtomic, DateTimeOffset CreatedAt)
{
    public static SolanaReceiptRequest Create(FlowPaymentAttempt attempt, FlowSettlementEvidence evidence) =>
        new(attempt.Id, BindingFor(attempt), evidence.TransactionId, evidence.Destination, evidence.AmountAtomic, attempt.CreatedAt);

    public static string BindingFor(FlowPaymentAttempt attempt) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        System.Text.Json.JsonSerializer.Serialize(new { attempt.Id, attempt.StoreId, attempt.InvoiceId,
            attempt.FlowId, attempt.EnvironmentId, attempt.ApiEndpoint, attempt.CreationRequest,
            CreatedAt = attempt.CreatedAt.ToUniversalTime().Ticks / 10,
            ExpiresAt = attempt.ExpiresAt.ToUniversalTime().Ticks / 10,
            RequestedUsd = attempt.RequestedUsd.ToString("G29", CultureInfo.InvariantCulture) }))));
}

public sealed record SolanaReceiptProof(SolanaReceiptRequest Request, string Network, string TokenAccount,
    string AmountAtomic, long Slot, DateTimeOffset BlockTime)
{
    public const string Mainnet = "5eykt4UsFv8P8NJdTREpY1vzqKqZKvdpKuc147dw2N9d";
    public bool Matches(FlowPaymentAttempt attempt, FlowSettlementEvidence evidence) =>
        Network == Mainnet && Request == SolanaReceiptRequest.Create(attempt, evidence) &&
        AmountAtomic == evidence.AmountAtomic && Slot > 0 && BlockTime > attempt.CreatedAt &&
        ulong.TryParse(AmountAtomic, NumberStyles.None, CultureInfo.InvariantCulture, out var amount) && amount > 0;
}

public sealed record SolanaReceiptObservation(ReceiptVerificationState State, ReceiptReason Reason,
    string? VerifiedAmountAtomic = null, SolanaReceiptProof? Proof = null);

// Stable safe projection, available even when no BTCPay payment exists. Future
// native webhook triggers can consume revisions without interpreting raw payloads.
public sealed record FlowReceiptVerificationResult(string AttemptId, string State, string Reason,
    DateTimeOffset? ObservedAt, long Revision, string? ReportedAmountAtomic, string? VerifiedAmountAtomic,
    DateTimeOffset? RetryAt);

public interface ISolanaReceiptVerifier
{
    ReceiptReason? ConfigurationError { get; }
    Task<SolanaReceiptObservation> VerifyAsync(SolanaReceiptRequest request, CancellationToken cancellationToken = default);
}
