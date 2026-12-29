using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BTCPayServer.Plugins.Fireblocks.Data.Migrations;

[DbContext(typeof(FireblocksDbContext))]
[Migration("20261229000000_AddReceiptNotifications")]
public sealed class AddReceiptNotifications : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Baseline all pre-upgrade attempts, including never-observed ones, so
        // ordinary first polling cannot generate a historical notification flood.
        migrationBuilder.AddColumn<bool>("receipt_notification_baselined", schema: "Fireblocks",
            table: "fireblocks_payment_attempts", nullable: false, defaultValue: false);
        var prefix = ActiveProvider == "Microsoft.EntityFrameworkCore.Sqlite" ? "" : "\"Fireblocks\".";
        migrationBuilder.Sql($"UPDATE {prefix}fireblocks_payment_attempts SET receipt_notification_baselined = TRUE");
        migrationBuilder.CreateTable("fireblocks_receipt_notifications", schema: "Fireblocks", columns: t => new
        {
            store_id = t.Column<string>(maxLength: 100, nullable: false),
            invoice_id = t.Column<string>(maxLength: 100, nullable: false),
            attempt_id = t.Column<string>(maxLength: 64, nullable: false),
            revision = t.Column<long>(nullable: false),
            receipt = t.Column<string>(nullable: false),
            created_at = t.Column<DateTimeOffset>(nullable: false),
            next_dispatch_at = t.Column<DateTimeOffset>(nullable: true),
            abandoned_at = t.Column<DateTimeOffset>(nullable: true),
            webhook_ids = t.Column<string>(nullable: true)
        }, constraints: t => t.PrimaryKey("PK_fireblocks_receipt_notifications", n => new { n.store_id, n.invoice_id, n.attempt_id, n.revision }));
        migrationBuilder.CreateIndex("ix_fireblocks_receipt_notifications_dispatch", "fireblocks_receipt_notifications",
            "next_dispatch_at", schema: "Fireblocks");
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new InvalidOperationException("Pending receipt notifications must be retained. Automatic rollback is not supported.");
}
