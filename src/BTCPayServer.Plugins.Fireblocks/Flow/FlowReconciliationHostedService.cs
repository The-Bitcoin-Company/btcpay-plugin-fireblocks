using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Fireblocks.Flow;

/// <summary>Waits for native event subscribers at host startup, then recovers outstanding attempts every minute.</summary>
public sealed class FlowReconciliationHostedService(
    IFlowReconciliationService reconciliation,
    IFlowInvoiceRecoveryService invoiceRecovery,
    ILogger<FlowReconciliationHostedService> logger,
    IHostApplicationLifetime applicationLifetime,
    TimeSpan? pollInterval = null) : BackgroundService
{
    private readonly TimeSpan _pollInterval = pollInterval ?? TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Do not wait in StartAsync: that would prevent ApplicationStarted.
        // All native hosted-service subscriptions exist when this token fires.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (applicationLifetime.ApplicationStarted.Register(() => started.TrySetResult()))
        {
            try { await started.Task.WaitAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
        var invoiceRepairCompleted = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            if (!invoiceRepairCompleted)
            {
                try
                {
                    await invoiceRecovery.RepairRecordedSettlementsAsync(stoppingToken);
                    invoiceRepairCompleted = true;
                }
                catch (Exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("Invoice repair for recorded Flow settlements failed and will be retried; ordinary reconciliation will continue");
                }
            }
            try
            {
                await reconciliation.ReconcileOutstandingAsync(stoppingToken);
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("The periodic Flow reconciliation pass failed; the next pass will retry");
            }
            try
            {
                await Task.Delay(_pollInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
