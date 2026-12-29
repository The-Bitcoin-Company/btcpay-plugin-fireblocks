using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.Webhooks;

namespace BTCPayServer.Plugins.Fireblocks.Flow;

// This event contains only committed, safe data, never a tracked attempt.
public sealed record FlowReceiptVerificationChanged(string StoreId, string InvoiceId, FlowReceiptVerificationResult Receipt);

public sealed class FlowReceiptWebhookEvent : StoreWebhookEvent
{
    public const string EventType = "FireblocksFlowReceiptVerificationChanged";
    public int SchemaVersion { get; set; } = 1;
    public string InvoiceId { get; set; } = "";
    public FlowReceiptVerificationResult Receipt { get; set; } = null!;
}

public sealed class FlowReceiptWebhookProvider : WebhookTriggerProvider<FlowReceiptVerificationChanged>
{
    protected override StoreWebhookEvent GetWebhookEvent(FlowReceiptVerificationChanged evt) => new FlowReceiptWebhookEvent
    {
        Type = FlowReceiptWebhookEvent.EventType, StoreId = evt.StoreId, InvoiceId = evt.InvoiceId, Receipt = evt.Receipt
    };
}
