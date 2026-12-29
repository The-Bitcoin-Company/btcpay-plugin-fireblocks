using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using BTCPayServer.Rating;
using BTCPayServer.Services.Invoices;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.Fireblocks.Payments;

public enum FlowPaymentRecordResult
{
    Recorded,
    AlreadyRecorded,
    Conflict
}

public interface IFlowPaymentRecorder
{
    Task<FlowPaymentRecordResult> RecordAsync(
        FlowPaymentAttempt attempt,
        FlowSettlementEvidence evidence,
        SolanaReceiptProof? proof,
        CancellationToken cancellationToken = default);
}

public sealed class BtcPayFlowPaymentRecorder(
    InvoiceRepository invoiceRepository,
    PaymentService paymentService,
    FireblocksPaymentMethodHandler handler,
    EventAggregator eventAggregator,
    IFlowPaymentAttemptRepository? attempts = null) : IFlowPaymentRecorder
{
    public async Task<FlowPaymentRecordResult> RecordAsync(
        FlowPaymentAttempt attempt,
        FlowSettlementEvidence evidence,
        SolanaReceiptProof? proof,
        CancellationToken cancellationToken = default)
    {
        if (!HasExpectedCredit(attempt, evidence, proof)) return FlowPaymentRecordResult.Conflict;
        var invoice = await invoiceRepository.GetInvoice(attempt.InvoiceId);
        if (invoice is null || invoice.StoreId != attempt.StoreId ||
            !string.Equals(invoice.Currency, "USD", StringComparison.OrdinalIgnoreCase))
            return FlowPaymentRecordResult.Conflict;
        var prompt = invoice.GetPaymentPrompt(handler.PaymentMethodId);
        if (prompt is null || handler.ParsePaymentPromptDetails(prompt.Details).UseBaseSepoliaTestnet != Profile(attempt).UseBaseSepoliaTestnet)
            return FlowPaymentRecordResult.Conflict;

        if (!HasExpectedCredit(attempt, evidence, proof)) return FlowPaymentRecordResult.Conflict;
        // Preserve the live USDC/1:1 policy. Test USD flows use direct USD credit;
        // their exact received USDC remains separate evidence, not a made-up rate.
        if (!Profile(attempt).UseBaseSepoliaTestnet)
        {
            if (invoice.TryGetRate(FireblocksStoreConfig.UsdcSymbol, out var rate) && rate != 1m)
                return FlowPaymentRecordResult.Conflict;
            if (rate == 0m)
            {
                if (!await EnsureUsdcRateAsync(invoice.Id))
                    return FlowPaymentRecordResult.Conflict;
                invoice = await invoiceRepository.GetInvoice(attempt.InvoiceId);
                prompt = invoice?.GetPaymentPrompt(handler.PaymentMethodId);
                if (invoice is null || prompt is null)
                    return FlowPaymentRecordResult.Conflict;
            }
        }

        var paymentData = CreatePaymentData(invoice, attempt, evidence, handler, proof);
        if (!Profile(attempt).UseBaseSepoliaTestnet && attempts is null) return FlowPaymentRecordResult.Conflict;
        await using var receiptLease = Profile(attempt).UseBaseSepoliaTestnet ? null :
            await attempts!.LockReceiptAsync(attempt, evidence.TransactionId, cancellationToken);
        // Final assertion after invoice/rate I/O, before AddPayment can write or publish.
        // Production reconciliation holds the existing durable store-admission lease.
        if (!Profile(attempt).UseBaseSepoliaTestnet && (attempts is null || proof is null ||
            !await attempts.HasReceiptAuthorizationAsync(attempt, evidence, proof, cancellationToken)))
            return FlowPaymentRecordResult.Conflict;
        var payment = await paymentService.AddPayment(paymentData, [evidence.TransactionId, attempt.FlowId!]);
        if (payment is null)
        {
            var refreshed = await invoiceRepository.GetInvoice(attempt.InvoiceId);
            var existing = refreshed?.GetPayments(false).SingleOrDefault(p =>
                p.Id == evidence.TransactionId && p.PaymentMethodId == handler.PaymentMethodId);
            if (existing is null || !IsMatchingPayment(existing, attempt, evidence, handler, proof))
                return FlowPaymentRecordResult.Conflict;
            // AddPayment may have committed before a crash prevented ReceivedPayment.
            // Wake the watcher idempotently so on-time accounting is reevaluated now.
            eventAggregator.Publish(new InvoiceNeedUpdateEvent(refreshed!.Id));
            return FlowPaymentRecordResult.AlreadyRecorded;
        }

        var updated = await invoiceRepository.GetInvoice(attempt.InvoiceId);
        if (updated is not null)
            eventAggregator.Publish(new InvoiceEvent(updated, InvoiceEvent.ReceivedPayment) { Payment = payment });
        return FlowPaymentRecordResult.Recorded;
    }

    public static bool IsMatchingPayment(
        PaymentEntity payment,
        FlowPaymentAttempt attempt,
        FlowSettlementEvidence evidence,
        FireblocksPaymentMethodHandler handler,
        SolanaReceiptProof? proof = null)
    {
        if (!HasExpectedCredit(attempt, evidence, proof)) return false;
        var testnet = Profile(attempt).UseBaseSepoliaTestnet;
        var expectedValue = testnet ? evidence.CreditedUsd!.Value : evidence.TokenAmount;
        if (payment.Value != expectedValue || !FireblocksStoreConfig.AddressEquals(Profile(attempt).ChainName, payment.Destination, evidence.Destination))
            return false;
        var details = payment.GetDetails<FireblocksPaymentDetails>(handler);
        // Crash recovery across the old test-only 1:1 recorder is safe only when
        // actual tokens exactly equal USD and the existing invoice rate is 1:1.
        var legacyTestCredit = testnet && payment.Currency == "USDC" && payment.Rate == 1m &&
            evidence.TokenAmount == evidence.CreditedUsd && details.CreditedUsd is null;
        if (payment.Currency != (testnet ? "USD" : "USDC") && !legacyTestCredit) return false;
        if (!legacyTestCredit && details.CreditedUsd != evidence.CreditedUsd) return false;
        return details.AttemptId == attempt.Id && details.FlowId == attempt.FlowId &&
            details.TransactionId == evidence.TransactionId && details.AmountAtomic == evidence.AmountAtomic &&
            details.Asset == FireblocksStoreConfig.UsdcSymbol && details.Network == Profile(attempt).ChainName &&
            details.ChainId == Profile(attempt).ChainId &&
            FireblocksStoreConfig.AddressEquals(Profile(attempt).ChainName, details.TokenAddress, Profile(attempt).TokenAddress) && details.TokenDecimals == FireblocksStoreConfig.UsdcDecimals;
    }

    private static bool HasExpectedCredit(FlowPaymentAttempt attempt, FlowSettlementEvidence evidence, SolanaReceiptProof? proof) =>
        Profile(attempt).UseBaseSepoliaTestnet
            ? evidence.CreditedUsd is > 0m && evidence.CreditedUsd == attempt.RequestedUsd
            : evidence.CreditedUsd is null && proof is not null && proof.Matches(attempt, evidence) && evidence.ReceivedAt >= proof.BlockTime;

    private static FireblocksStoreConfig Profile(FlowPaymentAttempt attempt)
    {
        var request = System.Text.Json.JsonSerializer.Deserialize<FlowPaymentLinkRequest>(attempt.CreationRequest)!;
        if (!FlowPaymentRequestFactory.TryGetProfile(request, out var profile))
            throw new InvalidOperationException("Invalid immutable Flow profile.");
        return profile;
    }

    private async Task<bool> EnsureUsdcRateAsync(string invoiceId)
    {
        // UpdatePrompt intentionally persists only prompt details. Rates live in the
        // invoice blob, so update that blob directly with the host's concurrency token.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await using var context = invoiceRepository.DbContextFactory.CreateContext();
            var data = await context.Invoices.FindAsync(invoiceId);
            if (data is null)
                return false;
            var persisted = data.GetBlob();
            if (persisted.TryGetRate(FireblocksStoreConfig.UsdcSymbol, out var existing))
                return existing == 1m;
            persisted.AddRate(new CurrencyPair(FireblocksStoreConfig.UsdcSymbol, "USD"), 1m);
            data.SetBlob(persisted);
            try
            {
                await context.SaveChangesAsync();
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                // Retry against the current blob; another writer may have added it.
            }
        }
        return false;
    }

    public static PaymentData CreatePaymentData(
        InvoiceEntity invoice,
        FlowPaymentAttempt attempt,
        FlowSettlementEvidence evidence,
        FireblocksPaymentMethodHandler handler,
        SolanaReceiptProof? proof = null)
    {
        if (!HasExpectedCredit(attempt, evidence, proof)) throw new InvalidOperationException("Settlement has no bound accounting credit.");
        var testnet = Profile(attempt).UseBaseSepoliaTestnet;
        var details = new FireblocksPaymentDetails
        {
            AttemptId = attempt.Id,
            FlowId = attempt.FlowId!,
            TransactionId = evidence.TransactionId,
            Asset = FireblocksStoreConfig.UsdcSymbol,
            Network = Profile(attempt).ChainName,
            ChainId = Profile(attempt).ChainId,
            TokenAddress = Profile(attempt).TokenAddress,
            TokenDecimals = FireblocksStoreConfig.UsdcDecimals,
            Amount = evidence.Amount,
            AmountAtomic = evidence.AmountAtomic,
            Destination = evidence.Destination,
            RequestedUsd = attempt.RequestedUsd,
            CreditedUsd = evidence.CreditedUsd,
            SettlementCompletedAt = evidence.CompletedAt?.ToUnixTimeSeconds(),
            ReceiptProof = proof is null ? null : System.Text.Json.JsonSerializer.Serialize(proof)
        };
        var blob = new PaymentBlob
        {
            Destination = evidence.Destination,
            PaymentMethodFee = 0m,
            Divisibility = testnet ? 2 : FireblocksStoreConfig.UsdcDecimals
        }.SetDetails(handler, details);
        return new PaymentData
        {
            Id = evidence.TransactionId,
            InvoiceDataId = invoice.Id,
            Created = evidence.ReceivedAt,
            Status = PaymentStatus.Settled,
            Currency = testnet ? "USD" : FireblocksStoreConfig.UsdcSymbol,
            Amount = testnet ? evidence.CreditedUsd!.Value : evidence.TokenAmount
        }.SetBlob(handler.PaymentMethodId, blob);
    }
}
