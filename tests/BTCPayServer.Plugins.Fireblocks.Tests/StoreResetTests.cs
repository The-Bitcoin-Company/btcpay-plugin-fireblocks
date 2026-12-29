using System.Diagnostics;
using BTCPayServer;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using BTCPayServer.Plugins.Fireblocks.Payments;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

// Real PostgreSQL: separate connections/guard instances must share the admission lock.
// This fixture owns a temporary Unix-socket-only cluster, never an operator database.
public sealed class ResetDatabase : IDisposable, IDbContextFactory<FireblocksDbContext>
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "fb31-" + Guid.NewGuid().ToString("N"));
    public ApplicationDbContextFactory Stores { get; }
    private readonly string connection;
    private static string Tool(string name)
    {
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(p => Path.Combine(p, name));
        if (Directory.Exists("/usr/lib/postgresql"))
            paths = paths.Concat(Directory.GetDirectories("/usr/lib/postgresql").Select(p => Path.Combine(p, "bin", name)));
        return paths.FirstOrDefault(File.Exists) ?? throw new InvalidOperationException("Install PostgreSQL server tools (initdb and pg_ctl), or use nix develop.");
    }
    private void Run(string name, params string[] args)
    {
        var start = new ProcessStartInfo(Tool(name)) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000)) { process.Kill(true); throw new TimeoutException(name); }
        if (process.ExitCode != 0) throw new InvalidOperationException(name + ": " + error.Result + output.Result);
    }
    public ResetDatabase() : this(false) { }
    internal ResetDatabase(bool migrateHost)
    {
        Directory.CreateDirectory(root);
        Run("initdb", "-D", root + "/data", "-A", "trust", "-U", "fixture", "--no-locale", "--encoding=UTF8");
        Run("pg_ctl", "-D", root + "/data", "-l", root + "/server.log", "-o", $"-k {root} -h '' -F", "-w", "start");
        connection = $"Host={root};Database=postgres;Username=fixture;Pooling=false";
        Stores = new ApplicationDbContextFactory(Options.Create(new DatabaseOptions { ConnectionString = connection }), NullLoggerFactory.Instance);
        using var host = Stores.CreateContext();
        if (migrateHost) host.Database.Migrate();
        else host.Database.EnsureCreated();
        using var flow = CreateDbContext();
        flow.Database.ExecuteSqlRaw(flow.Database.GenerateCreateScript());
    }
    public FireblocksDbContext CreateDbContext() => new(new DbContextOptionsBuilder<FireblocksDbContext>().UseNpgsql(connection).Options);
    public void Dispose()
    {
        Run("pg_ctl", "-D", root + "/data", "-m", "immediate", "-w", "stop");
        Directory.Delete(root, true);
    }
}

public sealed class StoreResetTests(ResetDatabase database) : IClassFixture<ResetDatabase>
{
    private FireblocksStoreGuard Guard() => new(database.Stores, database, new HttpContextAccessor());
    private async Task<string> Seed(bool testnet)
    {
        var id = Guid.NewGuid().ToString("N");
        await using var db = database.Stores.CreateContext();
        var store = new StoreData { Id = id, StoreName = "fixture", StoreWebsite = "", DerivationStrategies = "{}", StoreBlob = "{}" };
        var config = TestData.Config();
        config.UseBaseSepoliaTestnet = testnet;
        config.SolanaDestinationAddress = testnet ? "0x1111111111111111111111111111111111111111" : config.SolanaDestinationAddress;
        store.SetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod, config.ToStorageToken(JsonSerializer.CreateDefault()));
        db.Stores.Add(store);
        db.StoreSettings.AddRange(
            new StoreSettingData { StoreId = id, Name = "Fireblocks.CoreApi", Value = "{\"privateKey\":\"secret-key\"}" },
            new StoreSettingData { StoreId = id, Name = "Fireblocks.Signer", Value = "{\"key\":\"local-key\"}" },
            new StoreSettingData { StoreId = id, Name = "Unrelated", Value = "{\"keep\":true}" });
        await db.SaveChangesAsync();
        return id;
    }
    private async Task<FireblocksStoreConfig> Config(string id)
    {
        await using var db = database.Stores.CreateContext();
        var store = await db.Stores.FindAsync(id);
        return FireblocksStoreConfig.Parse(store!.GetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod)!, JsonSerializer.CreateDefault());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelIsNonDestructiveAndConfirmedResetStartsBlankInEitherDirection(bool initial)
    {
        var id = await Seed(initial);
        var other = await Seed(initial);
        var before = await Config(id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Guard().ResetAsync(id, !initial, false));
        Assert.Equal(before.ApiCredential, (await Config(id)).ApiCredential);
        await Guard().ResetAsync(id, !initial, true);
        var blank = await Config(id);
        Assert.Equal(!initial, blank.UseBaseSepoliaTestnet);
        Assert.NotEmpty(blank.SetupId);
        Assert.Empty(blank.ApiCredential);
        Assert.Empty(blank.WebhookSecret);
        Assert.Empty(blank.EnvironmentId);
        Assert.Empty(blank.SolanaDestinationAddress);
        await using var db = database.Stores.CreateContext();
        var store = await db.Stores.FindAsync(id);
        Assert.Null(store!.GetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod, onlyEnabled: true));
        Assert.Single(await db.StoreSettings.Where(s => s.StoreId == id).ToListAsync());
        Assert.Equal(before.ApiCredential, (await Config(other)).ApiCredential);
        // Switching back starts blank again, rather than restoring the original profile.
        await Guard().ResetAsync(id, initial, true);
        var back = await Config(id);
        Assert.Equal(initial, back.UseBaseSepoliaTestnet);
        Assert.NotEqual(blank.SetupId, back.SetupId);
        Assert.Empty(back.ApiCredential);
        Assert.Empty(back.SolanaDestinationAddress);
        await Assert.ThrowsAsync<FlowPaymentCreationException>(() => Guard().AssertCurrentAsync(id, before));
    }

    [Theory]
    [InlineData("ApiCredential")]
    [InlineData("WebhookSecret")]
    [InlineData("HostedPaymentBaseUrl")]
    [InlineData("PaymentExpiryMinutes")]
    [InlineData("AcceptedRiskStates")]
    public async Task AdmissionRejectsEveryStaleConfigurationField(string field)
    {
        var id = await Seed(false);
        var stale = await Config(id);
        var current = await Config(id);
        var property = typeof(FireblocksStoreConfig).GetProperty(field)!;
        property.SetValue(current, field == "PaymentExpiryMinutes" ? 30 : field == "HostedPaymentBaseUrl" ? "https://different.example" : "rotated-value");
        await using var db = database.Stores.CreateContext();
        var store = await db.Stores.FindAsync(id);
        store!.SetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod, current.ToStorageToken(JsonSerializer.CreateDefault()));
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<FlowPaymentCreationException>(() => Guard().AssertCurrentAsync(id, stale));
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("Error")]
    [InlineData("Unknown")]
    public async Task UnresolvedCollectionProvisioningBlocksReset(string state)
    {
        var id = await Seed(false);
        await using var db = database.Stores.CreateContext();
        db.StoreSettings.Add(new StoreSettingData { StoreId = id, Name = "Fireblocks.CollectionVault",
            Value = new JObject { ["State"] = state, ["OperationId"] = "operation", ["AccountAttemptAmbiguous"] = true,
                ["ActivationRetryKey"] = "activation-retry" }.ToString() });
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Guard().ResetAsync(id, true, true));
        Assert.NotEmpty((await Config(id)).ApiCredential);
        Assert.Contains("activation-retry", (await db.StoreSettings.AsNoTracking().SingleAsync(s => s.StoreId == id && s.Name == "Fireblocks.CollectionVault")).Value);
    }

    [Fact]
    public async Task ResolvedCollectionIdentitiesAreHistoryNotRestorableSetup()
    {
        var id = await Seed(false);
        await using var db = database.Stores.CreateContext();
        db.StoreSettings.Add(new StoreSettingData { StoreId = id, Name = "Fireblocks.CollectionVault",
            Value = "{\"State\":\"Success\",\"WalletConfirmed\":true,\"OperationId\":\"operation\",\"VaultAccountId\":\"vault-id\",\"WalletKey\":\"wallet-idempotency-key\",\"ActivationTransactionId\":\"activation-tx\",\"Address\":\"old-address\",\"UnexpectedSecret\":\"do-not-archive\"}" });
        await db.SaveChangesAsync();
        await Guard().ResetAsync(id, true, true);
        var history = await db.StoreSettings.AsNoTracking().SingleAsync(s => s.StoreId == id && s.Name == "Fireblocks.TransactionHistory");
        Assert.Contains("activation-tx", history.Value);
        Assert.Contains("operation", history.Value);
        Assert.Contains("vault-id", history.Value);
        Assert.Contains("wallet-idempotency-key", history.Value);
        Assert.DoesNotContain("old-address", history.Value);
        Assert.DoesNotContain("do-not-archive", history.Value);
        Assert.DoesNotContain("Success", history.Value);
        Assert.False(await db.StoreSettings.AnyAsync(s => s.StoreId == id && s.Name == "Fireblocks.CollectionVault"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealRecorderRejectsAttemptForOppositeProfileInvoice(bool attemptTestnet)
    {
        var id = await Seed(attemptTestnet);
        var config = await Config(id);
        var handler = new FireblocksPaymentMethodHandler(null!);
        var invoiceId = Guid.NewGuid().ToString("N");
        var invoice = new BTCPayServer.Services.Invoices.InvoiceEntity
        {
            Id = invoiceId, StoreId = id, Currency = "USD", Price = 25m,
            Version = BTCPayServer.Services.Invoices.InvoiceEntity.Lastest_Version,
            Status = BTCPayServer.Client.Models.InvoiceStatus.New
        };
        invoice.AddRate(new BTCPayServer.Rating.CurrencyPair("USD", "USD"), 1m);
        invoice.AddRate(new BTCPayServer.Rating.CurrencyPair("USDC", "USD"), 1m);
        invoice.SetPaymentPrompt(handler.PaymentMethodId, new BTCPayServer.Services.Invoices.PaymentPrompt
        {
            Currency = "USD", Divisibility = 2, RateDivisibility = 2,
            Details = JObject.FromObject(new FireblocksPaymentPromptDetails
            {
                AttemptId = "attempt", FlowId = "flow", PaymentUrl = "https://pay.example/fixture", RequestedUsd = 25m,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds(), UseBaseSepoliaTestnet = !attemptTestnet
            }, handler.Serializer)
        });
        await using var db = database.Stores.CreateContext();
        var row = new InvoiceData { Id = invoiceId, StoreDataId = id, Status = "New" };
        row.SetBlob(invoice);
        db.Invoices.Add(row);
        await db.SaveChangesAsync();
        var attempt = new FlowPaymentAttempt
        {
            Id = "attempt", StoreId = id, InvoiceId = invoiceId, AttemptNumber = 1, State = FlowAttemptState.Created,
            CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15), RequestedUsd = 25m,
            ApiEndpoint = config.ApiEndpoint, EnvironmentId = config.EnvironmentId, FlowId = "flow",
            CreationRequest = System.Text.Json.JsonSerializer.Serialize(FlowPaymentRequestFactory.Create(config, invoiceId, "attempt", 25m, 900))
        };
        // Null downstream payment service deliberately proves the guard returns before any insertion call.
        var recorder = new BtcPayFlowPaymentRecorder(new BTCPayServer.Services.Invoices.InvoiceRepository(database.Stores, null!), null!, handler, null!);
        var evidence = new FlowSettlementEvidence("tx", "25", "25000000", 25m, DateTimeOffset.UtcNow, config.SolanaDestinationAddress, DateTimeOffset.UtcNow);
        Assert.Equal(FlowPaymentRecordResult.Conflict, await recorder.RecordAsync(attempt, evidence, null));
        Assert.False(await db.Payments.AnyAsync(p => p.InvoiceDataId == invoiceId));
    }

    [Theory]
    [InlineData(FlowAttemptState.Creating)]
    [InlineData(FlowAttemptState.Uncertain)]
    [InlineData(FlowAttemptState.Created)]
    public async Task OutstandingAttemptBlocksResetWithoutLosingSecrets(FlowAttemptState state)
    {
        var id = await Seed(false);
        var config = await Config(id);
        await using var db = database.CreateDbContext();
        db.PaymentAttempts.Add(new FlowPaymentAttempt
        {
            Id = Guid.NewGuid().ToString("N"), StoreId = id, InvoiceId = "invoice", State = state,
            AttemptNumber = 1, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15), RequestedUsd = 1m,
            ApiEndpoint = config.ApiEndpoint, EnvironmentId = config.EnvironmentId, CreationRequest = "{}"
        });
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Guard().ResetAsync(id, true, true));
        Assert.Equal(config.ApiCredential, (await Config(id)).ApiCredential);
    }

    [Fact]
    public async Task IndependentGuardsSerializeResetAgainstNewAttemptAdmission()
    {
        var id = await Seed(false);
        var config = await Config(id);
        var first = Guard();
        var second = Guard();
        var lease = await first.LockAsync(id);
        var reset = second.ResetAsync(id, true, true);
        await Task.Delay(100);
        Assert.False(reset.IsCompleted);
        // Simulates the durable Creating insert before releasing admission.
        await using (var db = database.CreateDbContext())
        {
            db.PaymentAttempts.Add(new FlowPaymentAttempt { Id = Guid.NewGuid().ToString("N"), StoreId = id,
                InvoiceId = "racing", State = FlowAttemptState.Creating, ApiEndpoint = config.ApiEndpoint,
                AttemptNumber = 1, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15), RequestedUsd = 1m,
                EnvironmentId = config.EnvironmentId, CreationRequest = "{}" });
            await db.SaveChangesAsync();
        }
        await lease.DisposeAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => reset);
        Assert.Equal(config.ApiCredential, (await Config(id)).ApiCredential);
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("Submitting")]
    [InlineData("Unknown")]
    [InlineData("Error")]
    public async Task LegacyUnresolvedTransferBlocksReset(string state)
    {
        var id = await Seed(false);
        await using var db = database.Stores.CreateContext();
        db.StoreSettings.Add(new StoreSettingData { StoreId = id, Name = "Fireblocks.VaultSweeps",
            Value = new JObject { ["records"] = new JArray(new JObject { ["state"] = state, ["id"] = "external-id" }) }.ToString() });
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Guard().ResetAsync(id, true, true));
        Assert.NotEmpty((await Config(id)).ApiCredential);
    }

    [Fact]
    public async Task ResetRetainsTransactionHistoryButNotAutomationSettings()
    {
        var id = await Seed(false);
        await using var db = database.Stores.CreateContext();
        db.StoreSettings.Add(new StoreSettingData { StoreId = id, Name = "Fireblocks.VaultSweeps",
            Value = "{\"AutomationEnabled\":true,\"Destination\":\"old-address\",\"Records\":[{\"State\":\"Completed\",\"Id\":\"external-id\",\"TransactionId\":\"tx-id\"}]}" });
        await db.SaveChangesAsync();
        await Guard().ResetAsync(id, true, true);
        var rows = await db.StoreSettings.AsNoTracking().Where(s => s.StoreId == id && s.Name.StartsWith("Fireblocks.")).ToListAsync();
        var history = Assert.Single(rows);
        Assert.Equal("Fireblocks.TransactionHistory", history.Name);
        Assert.Contains("external-id", history.Value);
        Assert.Contains("tx-id", history.Value);
        Assert.DoesNotContain("AutomationEnabled", history.Value);
        Assert.DoesNotContain("old-address", history.Value);
    }
}
