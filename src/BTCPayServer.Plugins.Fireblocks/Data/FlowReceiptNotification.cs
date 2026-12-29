namespace BTCPayServer.Plugins.Fireblocks.Data;

// Only the safe, immutable receipt projection is retained here. This is a
// commit-to-native-webhook handoff, never another reconciliation/payment owner.
public sealed class FlowReceiptNotification
{
    public string StoreId { get; set; } = "";
    public string InvoiceId { get; set; } = "";
    public string AttemptId { get; set; } = "";
    public long Revision { get; set; }
    public string Receipt { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? NextDispatchAt { get; set; }
    public DateTimeOffset? AbandonedAt { get; set; }
    public string? WebhookIds { get; set; }
}
