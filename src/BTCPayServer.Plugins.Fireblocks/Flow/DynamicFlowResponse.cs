using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace BTCPayServer.Plugins.Fireblocks.Flow;

/// <summary>Dynamic v0 server read contract, distinct from our accounting model.</summary>
public sealed class DynamicFlowResponse
{
    private static readonly JsonSerializerOptions QuoteSerializer = new(JsonSerializerDefaults.Web);
    public string? Id { get; init; }
    public string? Mode { get; init; }
    public string? Amount { get; init; }
    public string? Currency { get; init; }
    // Decode optional quote evidence without making legacy live reconciliation
    // depend on quote shapes it never used. Missing/invalid evidence fails the
    // Base Sepolia USD policy later; it cannot authorize credit.
    public JsonElement? QuoteVersion { get; init; }
    public JsonElement? Quote { get; init; }
    public string? ExecutionState { get; init; }
    public string? SettlementState { get; init; }
    public string? RiskState { get; init; }
    public string? SettlementTxHash { get; init; }
    public string? TxHash { get; init; }
    public string? ExchangeTransactionId { get; init; }
    public string? SettledAmount { get; init; }
    public string? ToChainName { get; init; }
    public FlowMemo? Memo { get; init; }
    public FlowSettlementConfig? SettlementConfig { get; init; }
    public FlowDestinationConfig? DestinationConfig { get; init; }
    public DynamicSettlementData? Settlement { get; init; }

    // Environment is bound by the authenticated server URL, not a response field.
    public FlowSnapshot ToSnapshot(string environmentId) => new()
    {
        Id = Id,
        EnvironmentId = environmentId,
        Mode = Mode,
        RequestedAmount = Amount,
        Currency = Currency,
        QuoteVersion = ReadQuoteVersion(),
        Quote = ReadQuote(),
        Status = ExecutionState,
        PaymentEvidenceReported = !string.IsNullOrEmpty(TxHash) || !string.IsNullOrEmpty(ExchangeTransactionId) ||
            !string.IsNullOrEmpty(SettlementTxHash) || SettledAmount is not (null or "0") || Settlement is not null,
        Memo = Memo,
        SettlementConfig = SettlementConfig,
        DestinationConfig = DestinationConfig,
        Execution = new FlowExecutionStatus { Status = ExecutionState },
        Risk = new FlowRiskStatus { Status = RiskState },
        Settlement = new FlowSettlementStatus
        {
            Status = SettlementState,
            AmountAtomic = Settlement?.Amount,
            Amount = TokenAmount(Settlement?.Amount),
            TransactionId = SettlementTxHash,
            Destination = Settlement?.ToAddress,
            ChainName = ToChainName,
            ChainId = Settlement?.ToChainId,
            TokenAddress = Settlement?.ToToken,
            Symbol = Settlement?.ToTokenInfo?.Symbol,
            TokenDecimals = Settlement?.ToTokenInfo?.Decimals,
            CompletedAt = Settlement?.CompletedAt
        }
    };

    private int? ReadQuoteVersion()
    {
        if (QuoteVersion is not { } raw) return null;
        if (raw.ValueKind == JsonValueKind.Number && raw.TryGetInt32(out var number)) return number;
        return raw.ValueKind == JsonValueKind.String && int.TryParse(raw.GetString(), NumberStyles.None,
            CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private FlowQuoteEvidence? ReadQuote()
    {
        if (Quote is not { ValueKind: JsonValueKind.Object } raw) return null;
        try { return raw.Deserialize<FlowQuoteEvidence>(QuoteSerializer); }
        catch (JsonException) { return null; }
    }

    private static string? TokenAmount(string? atomic)
    {
        // Strict unsigned integer input; never round, use USD value, or infer from a quote.
        if (atomic is not { Length: > 0 and <= 28 } ||
            !BigInteger.TryParse(atomic, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0)
            return null;
        return ((decimal)value / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture);
    }
}

public sealed class DynamicSettlementData
{
    public string? Amount { get; init; }
    public string? ToChainId { get; init; }
    public string? ToToken { get; init; }
    public string? ToAddress { get; init; }
    public DynamicTokenInfo? ToTokenInfo { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
}

public sealed class DynamicTokenInfo
{
    public string? Symbol { get; init; }
    public int? Decimals { get; init; }
}
