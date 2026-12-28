namespace BTCPayServer.Plugins.Fireblocks.Data;

// Primary key is installation-wide, not store-scoped. Null AttemptId is a
// permanent tombstone for conflicting legacy reservations, never a free claim.
public sealed class FlowReceiptClaim
{
    public required string Network { get; set; }
    public required string Signature { get; set; }
    public string? AttemptId { get; set; }
    public string? Proof { get; set; }
}
