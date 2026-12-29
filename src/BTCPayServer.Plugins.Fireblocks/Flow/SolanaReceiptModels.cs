using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BTCPayServer.Plugins.Fireblocks.Data;

namespace BTCPayServer.Plugins.Fireblocks.Flow;

public enum ReceiptVerificationState { Pending, Held, Verified }

// Closed vocabulary only: never persist an RPC error, URL or provider payload.
public enum ReceiptReason
{
    AwaitingProvider, ConfigurationMissing, ConfigurationInvalid, RpcUnavailable, NotFinalized,
    InvalidSignature, WrongNetwork, UnsupportedTransaction, FailedTransaction, IncompleteMetadata,
    StaleTransaction, UncertainTime, UnsupportedDestination, AtaCreationUnsupported,
    WrongAssetOrOwner, AmbiguousMovements, AmountMismatch, BindingChanged, SignatureConflict, FinalizedReceipt,
    ProviderEvidenceHeld, MerchantFeeAttributionUnsupported, OverpaymentReview, ProviderTerminal, ProviderUnavailable
}

public sealed record SolanaReceiptRequest(string AttemptId, string Binding, string Signature,
    string Destination, string AmountAtomic, DateTimeOffset CreatedAt, bool MerchantFeeConfigured = false,
    string? InvoiceAmountAtomic = null, int MerchantFeeBasisPoints = 0)
{
    public static SolanaReceiptRequest Create(FlowPaymentAttempt attempt, FlowSettlementEvidence evidence)
    {
        var fee = ReadFee(attempt, evidence.Destination);
        // Request creation admits cents only. Integer arithmetic avoids rounding the
        // invoice, threshold or gross receipt, even beyond IEEE-754 precision.
        var invoice = attempt.RequestedUsd > 0 && decimal.Round(attempt.RequestedUsd, 2) == attempt.RequestedUsd
            ? (BigInteger.Parse(attempt.RequestedUsd.ToString("0.00", CultureInfo.InvariantCulture).Replace(".", ""), CultureInfo.InvariantCulture) * 10000)
                .ToString(CultureInfo.InvariantCulture) : "0";
        return new(attempt.Id, BindingFor(attempt), evidence.TransactionId, evidence.Destination, evidence.AmountAtomic,
            new DateTimeOffset(attempt.CreatedAt.ToUniversalTime().Ticks / 10 * 10, TimeSpan.Zero), fee.Configured, invoice, fee.Bps);
    }

    private static (bool Configured, int Bps) ReadFee(FlowPaymentAttempt attempt, string destination)
    {
        try
        {
            using var json = JsonDocument.Parse(attempt.CreationRequest);
            var fields = json.RootElement.EnumerateObject().Where(p => p.Name.Equals("feeConfig", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (fields.Length == 0 || fields is [{ Value.ValueKind: JsonValueKind.Null }]) return (false, 0);
            if (fields.Length != 1) return (true, -1);
            if (AmbiguousFields(fields[0].Value)) return (true, -1);
            var config = fields[0].Value.Deserialize<FlowFeeConfig>();
            if (config?.Recipients is not [{ } recipient] || recipient.WalletAddress != destination ||
                recipient.Percentage < 0 || recipient.Percentage > .002m || recipient.Percentage * 10000 != decimal.Truncate(recipient.Percentage * 10000))
                return (true, -1);
            return (true, (int)(recipient.Percentage * 10000));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException) { return (true, -1); }
    }

    private static bool AmbiguousFields(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray().Any(AmbiguousFields);
        if (value.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return value.EnumerateObject().Any(p => !names.Add(p.Name) || AmbiguousFields(p.Value));
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool ValidFee => MerchantFeeConfigured ? MerchantFeeBasisPoints is >= 0 and <= 20 : MerchantFeeBasisPoints == 0;

    public bool RequiresOverpaymentReview(BigInteger gross) => InvoiceAmountAtomic is not null &&
        (!BigInteger.TryParse(InvoiceAmountAtomic, NumberStyles.None, CultureInfo.InvariantCulture, out var invoice) || invoice <= 0 ||
         gross * 10000 >= invoice * (11000 + MerchantFeeBasisPoints));

    public bool IsAdditionalFee(BigInteger fee) => ValidFee && MerchantFeeConfigured && fee > 0 &&
        BigInteger.TryParse(InvoiceAmountAtomic, NumberStyles.None, CultureInfo.InvariantCulture, out var invoice) && invoice > 0 &&
        fee * 10000 == invoice * MerchantFeeBasisPoints;

    public bool Matches(FlowPaymentAttempt attempt, FlowSettlementEvidence evidence)
    {
        var expected = Create(attempt, evidence);
        // Older fee-free proof envelopes did not repeat invoice units. Their hash
        // already binds that value. Never supply missing fee attribution this way.
        var normalized = InvoiceAmountAtomic is null && !MerchantFeeConfigured
            ? this with { InvoiceAmountAtomic = expected.InvoiceAmountAtomic } : this;
        return expected.ValidFee && normalized == expected;
    }

    public static string BindingFor(FlowPaymentAttempt attempt) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new { attempt.Id, attempt.StoreId, attempt.InvoiceId,
            attempt.FlowId, attempt.EnvironmentId, attempt.ApiEndpoint, attempt.CreationRequest,
            CreatedAt = attempt.CreatedAt.ToUniversalTime().Ticks / 10,
            ExpiresAt = attempt.ExpiresAt.ToUniversalTime().Ticks / 10,
            RequestedUsd = attempt.RequestedUsd.ToString("G29", CultureInfo.InvariantCulture) }))));
}

public sealed record SolanaReceiptProof(SolanaReceiptRequest Request, string Network, string TokenAccount,
    string AmountAtomic, long Slot, DateTimeOffset BlockTime, string? GrossAmountAtomic = null, string? AdditionalFeeAmountAtomic = null)
{
    public const string Mainnet = "5eykt4UsFv8P8NJdTREpY1vzqKqZKvdpKuc147dw2N9d";
    [System.Text.Json.Serialization.JsonIgnore]
    public string Gross => GrossAmountAtomic ?? AmountAtomic;
    [System.Text.Json.Serialization.JsonIgnore]
    public string AdditionalFee => AdditionalFeeAmountAtomic ?? "0";
    public bool Matches(FlowPaymentAttempt attempt, FlowSettlementEvidence evidence)
    {
        var expected = SolanaReceiptRequest.Create(attempt, evidence);
        return Network == Mainnet && Request is not null && Request.Matches(attempt, evidence) && AmountAtomic == evidence.AmountAtomic &&
            Slot > 0 && BlockTime > attempt.CreatedAt.AddSeconds(2) &&
            SolanaAddress.IsCanonical(Request.Destination, 32) && TokenAccount == SolanaAddress.AssociatedTokenAccount(Request.Destination) &&
            Units(AmountAtomic, out var amount) && amount > 0 && evidence.TokenAmount == amount / 1_000_000m &&
            Units(Gross, out var gross) && Units(AdditionalFee, out var fee) &&
            (BigInteger)amount + fee == gross && (fee == 0 || expected.IsAdditionalFee(fee)) && !expected.RequiresOverpaymentReview(gross);
    }

    public bool EquivalentTo(SolanaReceiptProof other, FlowPaymentAttempt attempt, FlowSettlementEvidence evidence) =>
        Matches(attempt, evidence) && other.Matches(attempt, evidence) && Network == other.Network &&
        TokenAccount == other.TokenAccount && AmountAtomic == other.AmountAtomic && Slot == other.Slot &&
        BlockTime == other.BlockTime && Gross == other.Gross && AdditionalFee == other.AdditionalFee;

    private static bool Units(string value, out ulong amount)
    {
        amount = 0;
        return value is { Length: > 0 and <= 20 } && (value.Length == 1 || value[0] != '0') &&
            ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out amount);
    }
}

public sealed record SolanaReceiptObservation(ReceiptVerificationState State, ReceiptReason Reason,
    string? VerifiedAmountAtomic = null, SolanaReceiptProof? Proof = null);

// Shared v1 safe projection for the store UI and native webhook. Never serialize
// an attempt, proof or provider object at either boundary.
public sealed record FlowReceiptVerificationResult(string AttemptId, string State, string Reason,
    DateTimeOffset? ObservedAt, long Revision, string? ReportedAmountAtomic, string? VerifiedAmountAtomic,
    DateTimeOffset? RetryAt)
{
    public static FlowReceiptVerificationResult FromAttempt(FlowPaymentAttempt attempt) => new(attempt.Id,
        attempt.VerificationObservedAt is null ? "not_observed" :
            Enum.IsDefined(attempt.VerificationState) ? attempt.VerificationState.ToString().ToLowerInvariant() : "held",
        Enum.IsDefined(attempt.VerificationReason) ? attempt.VerificationReason.ToString() : nameof(ReceiptReason.ProviderEvidenceHeld),
        attempt.VerificationObservedAt?.ToUniversalTime(), attempt.VerificationRevision,
        Atomic(attempt.ReportedAmountAtomic), Atomic(attempt.VerifiedAmountAtomic), attempt.VerificationRetryAt?.ToUniversalTime());

    private static string? Atomic(string? value) => value is { Length: > 0 and <= 78 } &&
        BigInteger.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var units)
            ? units.ToString(CultureInfo.InvariantCulture) : null;
}

public interface ISolanaReceiptVerifier
{
    ReceiptReason? ConfigurationError { get; }
    Task<SolanaReceiptObservation> VerifyAsync(SolanaReceiptRequest request, CancellationToken cancellationToken = default);
}
