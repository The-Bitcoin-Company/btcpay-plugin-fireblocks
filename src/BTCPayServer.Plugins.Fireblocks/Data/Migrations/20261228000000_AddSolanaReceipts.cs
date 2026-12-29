using BTCPayServer.Plugins.Fireblocks.Flow;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BTCPayServer.Plugins.Fireblocks.Data.Migrations;

[DbContext(typeof(FireblocksDbContext))]
[Migration("20261228000000_AddSolanaReceipts")]
public sealed class AddSolanaReceipts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        const string schema = "Fireblocks", table = "fireblocks_payment_attempts";
        migrationBuilder.AddColumn<int>("verification_state", schema: schema, table: table, nullable: false, defaultValue: 0);
        migrationBuilder.AddColumn<int>("verification_reason", schema: schema, table: table, nullable: false, defaultValue: 0);
        migrationBuilder.AddColumn<long>("verification_revision", schema: schema, table: table, nullable: false, defaultValue: 0L);
        migrationBuilder.AddColumn<DateTimeOffset>("verification_observed_at", schema: schema, table: table, nullable: true);
        migrationBuilder.AddColumn<string>("reported_amount_atomic", schema: schema, table: table, maxLength: 78, nullable: true);
        migrationBuilder.AddColumn<string>("reported_signature", schema: schema, table: table, maxLength: 128, nullable: true);
        migrationBuilder.AddColumn<string>("verified_amount_atomic", schema: schema, table: table, maxLength: 78, nullable: true);
        migrationBuilder.AddColumn<string>("receipt_proof", schema: schema, table: table, nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>("verification_retry_at", schema: schema, table: table, nullable: true);
        migrationBuilder.AddColumn<int>("verification_failures", schema: schema, table: table, nullable: false, defaultValue: 0);
        migrationBuilder.CreateTable("fireblocks_receipt_claims", schema: schema, columns: t => new
        {
            network = t.Column<string>(maxLength: 64, nullable: false),
            signature = t.Column<string>(maxLength: 128, nullable: false),
            attempt_id = t.Column<string>(maxLength: 64, nullable: true),
            proof = t.Column<string>(nullable: true)
        }, constraints: t => t.PrimaryKey("PK_fireblocks_receipt_claims", c => new { c.network, c.signature }));
        // Conservatively import every existing reservation, even unparseable legacy
        // profiles. No historical payment/state is edited or declared verified.
        var prefix = ActiveProvider == "Microsoft.EntityFrameworkCore.Sqlite" ? "" : "\"Fireblocks\".";
        migrationBuilder.Sql($"""
            INSERT INTO {prefix}fireblocks_receipt_claims (network, signature, attempt_id, proof)
            SELECT '{SolanaReceiptProof.Mainnet}', settlement_transaction_id,
                   CASE WHEN COUNT(*) = 1 THEN MIN(id) ELSE NULL END, NULL
            FROM {prefix}fireblocks_payment_attempts
            WHERE settlement_transaction_id IS NOT NULL
            GROUP BY settlement_transaction_id
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new InvalidOperationException("Receipt claims are retained for payment safety. Automatic rollback is not supported.");
}
