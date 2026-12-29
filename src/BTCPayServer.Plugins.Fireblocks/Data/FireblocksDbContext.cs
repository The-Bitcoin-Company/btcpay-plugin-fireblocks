using BTCPayServer.Abstractions.Contracts;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.Fireblocks.Data;

[PluginDatabase("BTCPayServer.Plugins.Fireblocks_Migrations")]
public sealed class FireblocksDbContext(DbContextOptions<FireblocksDbContext> options)
    : BasePluginDbContext<FireblocksDbContext>(options)
{
    public FireblocksDbContext() : this(new DbContextOptions<FireblocksDbContext>())
    {
    }

    public DbSet<FlowPaymentAttempt> PaymentAttempts => Set<FlowPaymentAttempt>();
    public DbSet<FlowWebhookEvent> WebhookEvents => Set<FlowWebhookEvent>();
    public DbSet<FlowReceiptClaim> ReceiptClaims => Set<FlowReceiptClaim>();
    public DbSet<FlowReceiptNotification> ReceiptNotifications => Set<FlowReceiptNotification>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        // The host configures Npgsql. Tests may configure another EF provider; the
        // base class would otherwise add Npgsql a second time.
        if (!optionsBuilder.IsConfigured)
            base.OnConfiguring(optionsBuilder);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.HasDefaultSchema("Fireblocks");
        var attempt = modelBuilder.Entity<FlowPaymentAttempt>();
        attempt.ToTable("fireblocks_payment_attempts");
        attempt.HasKey(a => a.Id);
        attempt.Property(a => a.Id).HasColumnName("id").HasMaxLength(64);
        attempt.Property(a => a.StoreId).HasColumnName("store_id").HasMaxLength(100).IsRequired();
        attempt.Property(a => a.InvoiceId).HasColumnName("invoice_id").HasMaxLength(100).IsRequired();
        attempt.Property(a => a.AttemptNumber).HasColumnName("attempt_number");
        attempt.Property(a => a.CreatedAt).HasColumnName("created_at");
        attempt.Property(a => a.ExpiresAt).HasColumnName("expires_at");
        attempt.Property(a => a.ProviderExpiresAt).HasColumnName("provider_expires_at");
        attempt.Property(a => a.ApiEndpoint).HasColumnName("api_endpoint").HasMaxLength(2048).IsRequired();
        attempt.Property(a => a.EnvironmentId).HasColumnName("environment_id").HasMaxLength(200).IsRequired();
        attempt.Property(a => a.RequestedUsd).HasColumnName("requested_usd").HasColumnType("numeric(38,18)");
        attempt.Property(a => a.CreationRequest).HasColumnName("creation_request").IsRequired();
        // Preserve the terminal-state compare-and-set on tracked receipt writes.
        attempt.Property(a => a.State).HasColumnName("state").HasConversion<int>().IsConcurrencyToken();
        attempt.Property(a => a.FlowId).HasColumnName("flow_id").HasMaxLength(128);
        attempt.Property(a => a.PaymentUrl).HasColumnName("payment_url").HasMaxLength(2048);
        attempt.Property(a => a.Error).HasColumnName("error").HasMaxLength(512);
        attempt.Property(a => a.LastReconciledAt).HasColumnName("last_reconciled_at");
        attempt.Property(a => a.ProviderStatus).HasColumnName("provider_status").HasMaxLength(64);
        attempt.Property(a => a.RiskStatus).HasColumnName("risk_status").HasMaxLength(64);
        attempt.Property(a => a.SettlementTransactionId).HasColumnName("settlement_transaction_id").HasMaxLength(128).IsConcurrencyToken();
        attempt.Property(a => a.SettlementAmountAtomic).HasColumnName("settlement_amount_atomic").HasMaxLength(78);
        attempt.Property(a => a.SettlementAmount).HasColumnName("settlement_amount").HasColumnType("numeric(38,18)");
        attempt.Property(a => a.SettlementCompletedAt).HasColumnName("settlement_completed_at");
        attempt.Property(a => a.VerificationState).HasColumnName("verification_state").HasConversion<int>();
        attempt.Property(a => a.VerificationReason).HasColumnName("verification_reason").HasConversion<int>();
        attempt.Property(a => a.VerificationRevision).HasColumnName("verification_revision").IsConcurrencyToken();
        attempt.Property(a => a.VerificationObservedAt).HasColumnName("verification_observed_at");
        attempt.Property(a => a.ReceiptNotificationBaselined).HasColumnName("receipt_notification_baselined");
        attempt.Property(a => a.ReportedAmountAtomic).HasColumnName("reported_amount_atomic").HasMaxLength(78);
        attempt.Property(a => a.ReportedSignature).HasColumnName("reported_signature").HasMaxLength(128);
        attempt.Property(a => a.VerifiedAmountAtomic).HasColumnName("verified_amount_atomic").HasMaxLength(78);
        attempt.Property(a => a.ReceiptProof).HasColumnName("receipt_proof");
        attempt.Property(a => a.VerificationRetryAt).HasColumnName("verification_retry_at");
        attempt.Property(a => a.VerificationFailures).HasColumnName("verification_failures");
        var claim = modelBuilder.Entity<FlowReceiptClaim>();
        claim.ToTable("fireblocks_receipt_claims");
        claim.HasKey(c => new { c.Network, c.Signature });
        claim.Property(c => c.Network).HasColumnName("network").HasMaxLength(64);
        claim.Property(c => c.Signature).HasColumnName("signature").HasMaxLength(128);
        claim.Property(c => c.AttemptId).HasColumnName("attempt_id").HasMaxLength(64);
        claim.Property(c => c.Proof).HasColumnName("proof");
        attempt.HasIndex(a => new { a.StoreId, a.InvoiceId, a.AttemptNumber })
            .HasDatabaseName("ux_fireblocks_attempts_invoice_number")
            .IsUnique();
        attempt.HasIndex(a => a.FlowId)
            .HasDatabaseName("ix_fireblocks_attempts_flow_id")
            .IsUnique()
            .HasFilter("flow_id IS NOT NULL");

        var notification = modelBuilder.Entity<FlowReceiptNotification>();
        notification.ToTable("fireblocks_receipt_notifications");
        notification.HasKey(n => new { n.StoreId, n.InvoiceId, n.AttemptId, n.Revision });
        notification.Property(n => n.StoreId).HasColumnName("store_id").HasMaxLength(100);
        notification.Property(n => n.InvoiceId).HasColumnName("invoice_id").HasMaxLength(100);
        notification.Property(n => n.AttemptId).HasColumnName("attempt_id").HasMaxLength(64);
        notification.Property(n => n.Revision).HasColumnName("revision");
        notification.Property(n => n.Receipt).HasColumnName("receipt").IsRequired();
        notification.Property(n => n.CreatedAt).HasColumnName("created_at");
        notification.Property(n => n.NextDispatchAt).HasColumnName("next_dispatch_at");
        notification.Property(n => n.AbandonedAt).HasColumnName("abandoned_at");
        notification.Property(n => n.WebhookIds).HasColumnName("webhook_ids");
        notification.HasIndex(n => n.NextDispatchAt).HasDatabaseName("ix_fireblocks_receipt_notifications_dispatch");

        var webhook = modelBuilder.Entity<FlowWebhookEvent>();
        webhook.ToTable("fireblocks_webhook_events");
        webhook.HasKey(e => e.Id);
        webhook.Property(e => e.Id).HasColumnName("id").HasMaxLength(128);
        webhook.Property(e => e.StoreId).HasColumnName("store_id").HasMaxLength(100).IsRequired();
        webhook.Property(e => e.EventType).HasColumnName("event_type").HasMaxLength(64).IsRequired();
        webhook.Property(e => e.FlowId).HasColumnName("flow_id").HasMaxLength(128).IsRequired();
        webhook.Property(e => e.ReceivedAt).HasColumnName("received_at");
        webhook.Property(e => e.Payload).HasColumnName("payload").IsRequired();
        webhook.HasIndex(e => new { e.StoreId, e.FlowId })
            .HasDatabaseName("ix_fireblocks_webhooks_store_flow");
    }
}
