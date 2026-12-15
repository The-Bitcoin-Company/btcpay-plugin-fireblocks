using System.Security.Cryptography;
using System.Text.Json;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Wallets;
using BTCPayServer.Plugins.Fireblocks.Payments;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public sealed class SolanaSweepTests(ResetDatabase database) : IClassFixture<ResetDatabase>
{
    private const string Env = "00000000-0000-4000-8000-000000000001", Pass = "fixture strong passphrase";
    private readonly FireblocksStoreGuard guard = new(database.Stores, database, new HttpContextAccessor());
    private readonly EphemeralDataProtectionProvider keys = new();
    private static string Address() => NBitcoin.DataEncoders.Encoders.Base58.EncodeData(RandomNumberGenerator.GetBytes(32));
    private StoreWalletService Wallets() => new(database.Stores, guard, keys, new Sdk());
    private SolanaSweepService Service(Gateway gateway) => new(database.Stores, guard, Wallets(), gateway);

    [Theory]
    [InlineData("0")][InlineData("-1")][InlineData("1.0000001")][InlineData("1e2")][InlineData("1,000")][InlineData(" 1")]
    public void AmountIsExactWithoutRounding(string value) => Assert.Throws<WalletSetupException>(() => SolanaSweepService.ParseAmount(value));

    [Fact]
    public async Task StoreOwnershipAndProfileNeverComeFromSettlementAddress()
    {
        var owner = await Seed(); var pasted = await Seed(); var testnet = await Seed(true);
        var source = Address();
        await Activate(owner, source);
        await using (var db = database.Stores.CreateContext())
        {
            var store = await db.Stores.SingleAsync(s => s.Id == pasted);
            var config = TestData.Config(); config.SolanaDestinationAddress = source;
            store.SetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod, config.ToStorageToken(Newtonsoft.Json.JsonSerializer.CreateDefault()));
            await db.SaveChangesAsync();
        }
        var gateway = new Gateway(); var service = Service(gateway);
        foreach (var id in new[] { pasted, testnet })
        {
            Assert.False((await service.GetAsync(id)).CanSpend);
            await Assert.ThrowsAsync<WalletSetupException>(() => service.SaveRecipientAsync(id, Address()));
            await Assert.ThrowsAsync<WalletSetupException>(() => service.ReviewAsync(id, "1"));
            await Assert.ThrowsAsync<WalletSetupException>(() => service.ConfirmAsync(id, "invented", true));
        }
        Assert.Equal(0, gateway.Signs);
        await Assert.ThrowsAsync<WalletSetupException>(() => service.SaveRecipientAsync(owner, "not a key"));
        await Assert.ThrowsAsync<WalletSetupException>(() => service.SaveRecipientAsync(owner, source));
        gateway.InvalidRecipient = true;
        await Assert.ThrowsAsync<WalletSetupException>(() => service.SaveRecipientAsync(owner, Address()));
        Assert.Null((await service.GetAsync(owner)).Recipient);
    }

    [Fact]
    public async Task RecipientAndSignerChangesInvalidateReviewsAndNeverRedirectCheckout()
    {
        var store = await Seed(); var source = Address(); await Activate(store, source);
        var service = Service(new Gateway());
        await service.SaveRecipientAsync(store, Address());
        var first = await service.ReviewAsync(store, "1.000001");
        Assert.Equal(1_000_001UL, first.AmountAtomic);
        await service.SaveRecipientAsync(store, Address());
        await Assert.ThrowsAsync<WalletSetupException>(() => service.ConfirmAsync(store, first.Id, true));
        var second = await service.ReviewAsync(store, "1");
        await Assert.ThrowsAsync<WalletSetupException>(() => service.ConfirmAsync(store, second.Id, false));
        await Wallets().ClearAsync(store, (await Wallets().GetStatusAsync(store, default)).BindingId, true, default);
        await Activate(store, source);
        var page = await service.GetAsync(store);
        Assert.Null(page.Recipient); Assert.Null(page.Review);
        await Assert.ThrowsAsync<WalletSetupException>(() => service.ConfirmAsync(store, second.Id, true));
        await using var db = database.Stores.CreateContext();
        Assert.Null((await db.Stores.SingleAsync(s => s.Id == store)).GetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod));
    }

    [Fact]
    public async Task BalancesAndFeeCeilingAreRevalidatedAtConfirmation()
    {
        var store = await Seed(); await Activate(store, Address());
        var gateway = new Gateway(); var service = Service(gateway);
        await service.SaveRecipientAsync(store, Address());
        gateway.Quote = new(0, 10000000, 5000, 2039280);
        await Assert.ThrowsAsync<WalletSetupException>(() => service.ReviewAsync(store, "1"));
        gateway.Quote = new(2000000, 5000, 5000, 2039280);
        await Assert.ThrowsAsync<WalletSetupException>(() => service.ReviewAsync(store, "1"));
        gateway.Quote = new(2000000, 10000000, 5000, 2039280);
        var review = await service.ReviewAsync(store, "1");
        foreach (var quote in new[] { new SweepQuote(0, 10000000, 5000, 2039280), new(2000000, 0, 5000, 2039280), new(2000000, 10000000, 5001, 2039280) })
        {
            gateway.Quote = quote;
            await Assert.ThrowsAsync<WalletSetupException>(() => service.ConfirmAsync(store, review.Id, true));
        }
        Assert.Equal(0, gateway.Signs);
    }

    [Fact]
    public async Task ConcurrentDuplicateAndLostResponseKeepOneDurableIdentityAcrossRestart()
    {
        var store = await Seed(); var source = Address(); await Activate(store, source);
        var gateway = new Gateway(); var service = Service(gateway);
        await service.SaveRecipientAsync(store, Address());
        var review = await service.ReviewAsync(store, "1");
        gateway.DuringBroadcast = async signed =>
        {
            await using var db = database.Stores.CreateContext();
            var json = (await db.StoreSettings.AsNoTracking().SingleAsync(s => s.StoreId == store && s.Name == SweepJournal.HistoryKey)).Value;
            var durable = Assert.Single(SweepJournal.Read(json));
            Assert.Equal(signed.Signature, durable.Signature); Assert.Equal(signed.Transaction, durable.Transaction);
            throw new WalletSetupException("simulated lost RPC response after acceptance");
        };
        var responses = await Task.WhenAll(service.ConfirmAsync(store, review.Id, true), Service(gateway).ConfirmAsync(store, review.Id, true));
        Assert.All(responses, r => Assert.Equal("Pending", r.State));
        Assert.Equal(1, gateway.Signs);
        Assert.Single(gateway.Transactions.Distinct());
        // New service instances (no in-memory journal/lock) see the persistent guard.
        var restarted = Service(gateway);
        await Assert.ThrowsAsync<WalletSetupException>(() => restarted.ReviewAsync(store, "1"));
        await Assert.ThrowsAsync<WalletSetupException>(async () => await Wallets().ClearAsync(store, (await Wallets().GetStatusAsync(store, default)).BindingId, true, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => guard.ResetAsync(store, true, true));
        Assert.NotNull((await guard.GetResetStatusAsync(store)).LegacyBlocker);
        var other = await Seed();
        await Assert.ThrowsAsync<WalletSetupException>(() => restarted.TrackAsync(other, review.Id));
        gateway.DuringBroadcast = null; gateway.State = "Succeeded";
        Assert.Equal("Succeeded", (await restarted.TrackAsync(store, review.Id)).State);
        Assert.Equal(1, gateway.Signs);
        Assert.Single(gateway.Transactions.Distinct());
        Assert.Equal("Succeeded", (await restarted.ConfirmAsync(store, review.Id, true)).State);
        await guard.ResetAsync(store, true, true);
        Assert.Single((await restarted.GetAsync(store)).History);
        Assert.Null((await restarted.GetAsync(store)).Recipient);
        Assert.Null((await restarted.GetAsync(store)).Review);
        await guard.ResetAsync(store, false, true);
        await using var read = database.Stores.CreateContext();
        var config = (await read.Stores.SingleAsync(s => s.Id == store)).GetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod)!;
        var setup = FireblocksStoreConfig.Parse(config, Newtonsoft.Json.JsonSerializer.CreateDefault()).SetupId;
        await Activate(store, source, setup);
        Assert.Null((await restarted.GetAsync(store)).Recipient);
        await Assert.ThrowsAsync<WalletSetupException>(() => restarted.ReviewAsync(store, "1"));
    }

    [Fact]
    public async Task CrashAfterPersistenceBeforeSendReplaysOnlyOriginalBytesAndFinalFailureAllowsReset()
    {
        var store = await Seed(); await Activate(store, Address());
        var gateway = new Gateway(); var service = Service(gateway);
        await service.SaveRecipientAsync(store, Address()); var review = await service.ReviewAsync(store, "1");
        gateway.DuringBroadcast = _ => throw new OperationCanceledException();
        var pending = await service.ConfirmAsync(store, review.Id, true);
        gateway.DuringBroadcast = null; gateway.State = "Failed";
        Assert.Equal("Failed", (await Service(gateway).TrackAsync(store, pending.Id)).State);
        Assert.Equal(1, gateway.Signs); Assert.Single(gateway.Transactions.Distinct());
        await guard.ResetAsync(store, true, true);
        Assert.Equal("Failed", Assert.Single((await service.GetAsync(store)).History).State);
    }

    [Fact]
    public async Task ReviewExpiryRejectsAtExactBoundaryAndRequiresFreshReview()
    {
        var clock = new Clock(); var store = await Seed(); await Activate(store, Address());
        var gateway = new Gateway { State = "Succeeded" };
        var service = new SolanaSweepService(database.Stores, guard, Wallets(), gateway, clock);
        await service.SaveRecipientAsync(store, Address());
        var expired = await service.ReviewAsync(store, "1");
        clock.UtcNow = expired.ExpiresAt;
        await Assert.ThrowsAsync<WalletSetupException>(() => service.ConfirmAsync(store, expired.Id, true));
        Assert.Equal(0, gateway.Signs);
        var fresh = await service.ReviewAsync(store, "1");
        clock.UtcNow = fresh.ExpiresAt.AddTicks(-1);
        Assert.Equal("Succeeded", (await service.ConfirmAsync(store, fresh.Id, true)).State);
        Assert.Equal(1, gateway.Signs);
    }

    [Fact]
    public async Task IndependentRecoveryDoesNotCarryHistoryOrAuthorizeSpendingAndOldHostMustBeRetired()
    {
        var store = await Seed(); var source = Address(); await Activate(store, source);
        var gateway = new Gateway(); var service = Service(gateway);
        await service.SaveRecipientAsync(store, Address());
        var review = await service.ReviewAsync(store, "1");
        await service.ConfirmAsync(store, review.Id, true); // unresolved on original installation
        var other = await Seed();
        Assert.Contains("pending", (await Assert.ThrowsAsync<WalletSetupException>(() => Activate(other, source))).Message);

        // A recovery file is signing material, not a distributed journal. A
        // separate database cannot discover the original host's pending record.
        // The runbook requires reconciliation and retiring the old installation.
        using var freshDb = new ResetDatabase();
        var freshGuard = new FireblocksStoreGuard(freshDb.Stores, freshDb, new HttpContextAccessor());
        var freshWallet = new StoreWalletService(freshDb.Stores, freshGuard, new EphemeralDataProtectionProvider(), new Sdk());
        var freshStore = await Seed(db: freshDb);
        await freshWallet.ActivateAsync(freshStore, null, Env, "fixture-dedicated-wallet-token", Pass, Package(source), default);
        var freshGateway = new Gateway();
        var recovered = new SolanaSweepService(freshDb.Stores, freshGuard, freshWallet, freshGateway);
        var page = await recovered.GetAsync(freshStore);
        Assert.Equal(source, page.Source); Assert.Null(page.Recipient); Assert.Null(page.Review); Assert.Empty(page.History);
        await Assert.ThrowsAsync<WalletSetupException>(() => recovered.ConfirmAsync(freshStore, review.Id, true));
        Assert.Equal(0, freshGateway.Signs);
        await Assert.ThrowsAsync<WalletSetupException>(() => service.ReviewAsync(store, "1"));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private async Task<string> Seed(bool testnet = false, ResetDatabase? db = null)
    {
        var store = new StoreData { Id = Guid.NewGuid().ToString("N"), StoreName = "sweep fixture", StoreWebsite = "", DerivationStrategies = "{}", StoreBlob = "{}" };
        if (testnet) store.SetPaymentMethodConfig(FireblocksPaymentMethodHandler.PaymentMethod,
            new FireblocksStoreConfig { UseBaseSepoliaTestnet = true }.ToStorageToken(Newtonsoft.Json.JsonSerializer.CreateDefault()));
        await using var context = (db ?? database).Stores.CreateContext(); context.Stores.Add(store); await context.SaveChangesAsync(); return store.Id;
    }
    private Task Activate(string store, string address, string? setup = null) => Wallets().ActivateAsync(store, setup, Env, "fixture-dedicated-wallet-token", Pass, Package(address), default);
    private static byte[] Package(string address) => WalletRecoveryPackage.Encrypt(new WalletRecoveryData
        {
            EnvironmentId = Env,
            WalletMetadata = JsonSerializer.SerializeToElement(new { accountAddress = address, chainName = "SVM", walletId = "fixture", thresholdSignatureScheme = "TWO_OF_TWO", externalServerKeySharesBackupInfo = new { } }),
            ExternalServerKeyShares = JsonSerializer.SerializeToElement(new[] { new { secretShare = "fixture" } })
        }, Pass);
    private sealed class Sdk : IDynamicWalletSdk
    {
        public bool IsInstalled => true;
        public Task<WalletRecoveryData> CreateAsync(string environment, string token, CancellationToken ct) => throw new NotSupportedException();
        public Task VerifyAsync(WalletRecoveryData wallet, string environment, string token, CancellationToken ct) => Task.CompletedTask;
    }
    private sealed class Gateway : ISolanaSweepGateway
    {
        public int Signs;
        public bool InvalidRecipient;
        public string State = "Pending";
        public SweepQuote Quote = new(2000000, 10000000, 5000, 2039280);
        public Func<SignedSweep, Task>? DuringBroadcast;
        public readonly List<string> Transactions = [];
        public Task<SweepQuote> QuoteAsync(string source, string recipient, ulong amount, CancellationToken ct) =>
            InvalidRecipient ? throw new WalletSetupException("invalid recipient") : Task.FromResult(Quote);
        public Task<SignedSweep> SignAsync(WalletSigningAccess access, string recipient, ulong amount, ulong maxFee, CancellationToken ct)
        {
            Interlocked.Increment(ref Signs); return Task.FromResult(new SignedSweep("fixture-signature", "fixture-signed-bytes"));
        }
        public async Task<string> ReconcileAsync(SignedSweep signed, CancellationToken ct)
        {
            Transactions.Add(signed.Transaction);
            if (DuringBroadcast is not null) await DuringBroadcast(signed);
            return State;
        }
    }
}
