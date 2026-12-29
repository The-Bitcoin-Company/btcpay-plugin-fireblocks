using System.Text.Json;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Webhooks;
using BTCPayServer.Services.Invoices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Fireblocks.Flow;

/// <summary>
/// Recover the plugin commit -> native webhook handoff. All fanout, envelopes,
/// signatures, HTTP attempts, retries and redelivery remain native BTCPay work.
/// </summary>
public sealed class FlowReceiptNotificationDispatcher(
    IDbContextFactory<FireblocksDbContext> contextFactory,
    EventAggregator events,
    WebhookSender sender,
    InvoiceRepository invoices,
    TimeProvider clock,
    ILogger<FlowReceiptNotificationDispatcher> logger)
{
    public static readonly TimeSpan ReplayDelay = TimeSpan.FromMinutes(5);
    // Native request bodies are pruned after 60 days on the pinned host. Stop
    // replay well before that boundary; retain expired snapshots for inspection.
    public static readonly TimeSpan RecoveryWindow = TimeSpan.FromDays(7);

    public async Task DispatchAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var due = await context.ReceiptNotifications.AsNoTracking()
            .Where(n => n.AbandonedAt == null && (n.NextDispatchAt == null || n.NextDispatchAt <= now))
            .OrderBy(n => n.CreatedAt).Take(100).ToArrayAsync(ct);
        foreach (var item in due)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Recoverable compare-and-set lease, shared across processes.
                // A crash before publication leaves the item due after the delay.
                var claimed = await Row(context, item).Where(n => n.AbandonedAt == null && n.NextDispatchAt == item.NextDispatchAt)
                    .ExecuteUpdateAsync(u => u.SetProperty(n => n.NextDispatchAt, now + ReplayDelay), ct);
                if (claimed == 0) continue;
                if (item.CreatedAt + RecoveryWindow <= now)
                {
                    await Row(context, item).ExecuteUpdateAsync(u => u.SetProperty(n => n.AbandonedAt, now), ct);
                    logger.LogWarning("A Flow receipt notification exceeded its native handoff recovery window; its safe snapshot is retained for operator inspection");
                    continue;
                }

                var active = await sender.GetWebhooks(item.StoreId, FlowReceiptWebhookEvent.EventType);
                var targets = item.WebhookIds is null ? active.Select(w => w.Id).ToArray() : JsonSerializer.Deserialize<string[]>(item.WebhookIds)!;
                if (item.WebhookIds is null)
                    await Row(context, item).ExecuteUpdateAsync(u => u.SetProperty(n => n.WebhookIds, JsonSerializer.Serialize(targets)), ct);
                // Removed, disabled or unsubscribed targets no longer require a
                // handoff. A new subscription never initiates a historical scan.
                var required = targets.Intersect(active.Select(w => w.Id), StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
                if (required.Count > 0)
                {
                    // Reuse the native invoice delivery index/history. Match the
                    // full tuple, not just invoice, timestamp, or HTTP success.
                    foreach (var delivery in await invoices.GetWebhookDeliveries(item.InvoiceId))
                    {
                        if (required.Contains(delivery.WebhookId) && Matches(delivery, item))
                            required.Remove(delivery.WebhookId);
                    }
                }
                if (required.Count == 0)
                {
                    await Row(context, item).ExecuteDeleteAsync(ct);
                    continue;
                }

                var receipt = JsonSerializer.Deserialize<FlowReceiptVerificationResult>(item.Receipt)!;
                events.Publish(new FlowReceiptVerificationChanged(item.StoreId, item.InvoiceId, receipt));
                // Publish/enqueue are NOT durable acknowledgements. Retain the
                // immutable item until native attempt history confirms handoff.
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // No provider/receiver exception text, URLs, credentials or
                // errors are exposed. A failed handoff never calls accounting.
                logger.LogWarning("A Flow receipt notification handoff failed; committed state is unchanged and recovery will retry");
            }
        }
    }

    private static IQueryable<FlowReceiptNotification> Row(FireblocksDbContext context, FlowReceiptNotification item) =>
        context.ReceiptNotifications.Where(n => n.StoreId == item.StoreId && n.InvoiceId == item.InvoiceId &&
            n.AttemptId == item.AttemptId && n.Revision == item.Revision);

    private static bool Matches(WebhookDeliveryData delivery, FlowReceiptNotification item)
    {
        var blob = delivery.GetBlob();
        if (blob?.Request is null || blob.IsPruned()) return false;
        var webhook = blob.ReadRequestAs<FlowReceiptWebhookEvent>();
        return webhook.Type == FlowReceiptWebhookEvent.EventType && webhook.SchemaVersion == 1 &&
            webhook.StoreId == item.StoreId && webhook.InvoiceId == item.InvoiceId &&
            webhook.Receipt?.AttemptId == item.AttemptId && webhook.Receipt.Revision == item.Revision;
    }
}
