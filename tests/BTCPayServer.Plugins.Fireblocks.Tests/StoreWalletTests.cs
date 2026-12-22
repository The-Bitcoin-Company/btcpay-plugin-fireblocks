using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Controllers;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Payments;
using BTCPayServer.Plugins.Fireblocks.Wallets;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public sealed class StoreWalletTests(ResetDatabase database) : IClassFixture<ResetDatabase>
{
    private const string EnvironmentId = "00000000-0000-4000-8000-000000000001";
    private const string OtherEnvironment = "00000000-0000-4000-8000-000000000002";
    private const string Passphrase = "fixture strong passphrase";
    private const string Token = "fixture-dedicated-wallet-token";
    private const string Share = "fixture-secret-share";
    private readonly string address = NBitcoin.DataEncoders.Encoders.Base58.EncodeData(RandomNumberGenerator.GetBytes(32));
    private readonly string otherAddress = NBitcoin.DataEncoders.Encoders.Base58.EncodeData(RandomNumberGenerator.GetBytes(32));
    private const string SettingName = "Fireblocks.ServerWallet";
    private readonly FireblocksPaymentMethodHandler handler = new(null!);
    private readonly FireblocksStoreGuard guard = new(database.Stores, database, new HttpContextAccessor());

    [Fact]
    public async Task ActivatedWalletAddressOnlyBecomesFeeRecipientAfterExplicitFlowSave()
    {
        var store = await Seed(configured: true);
        var service = Service(new FixtureSdk(address));
        await service.ActivateAsync(store.Id, "", EnvironmentId, Token, Passphrase,
            WalletRecoveryPackage.Encrypt(Data(address), Passphrase), default);
        var before = Before(store);
        var http = new DefaultHttpContext();
        http.SetStoreData(store);
        using var events = new BTCPayServer.EventAggregator(new BTCPayServer.Logging.Logs());
        var controller = new UIFireblocksController(new StoreConfigurationWriter(new BTCPayServer.Services.Stores.StoreRepository(
                database.Stores, new Newtonsoft.Json.JsonSerializerSettings(), events, null!)), handler,
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), wallets: service)
        {
            ControllerContext = new ControllerContext { HttpContext = http, RouteData = new() },
            TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(http, new FixtureTempProvider())
        };
        var model = Assert.IsType<FireblocksStoreConfigViewModel>(Assert.IsType<ViewResult>(await controller.Configure()).Model);
        Assert.Equal(address, model.Wallet!.Address);
        Assert.False(model.MerchantFeeEnabled);
        Assert.NotEqual(address, model.SolanaDestinationAddress);
        Assert.Equal(before, await Snapshot(store.Id));
        // Mirrors Use as Flow settlement address, then explicit opt-in and Save.
        model.SolanaDestinationAddress = model.Wallet.Address!;
        model.MerchantFeeEnabled = true;
        model.MerchantFeeBasisPoints = 20;
        Assert.IsType<RedirectToActionResult>(await controller.Configure(model));
        var saved = handler.ParsePaymentMethodConfig(Newtonsoft.Json.Linq.JToken.Parse((await Snapshot(store.Id)).Config!));
        Assert.Empty(saved.Validate());
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(
            BTCPayServer.Plugins.Fireblocks.Flow.FlowPaymentRequestFactory.Create(saved, "invoice", "attempt", 2m, 60)));
        var body = json.RootElement;
        Assert.Equal("2.00", body.GetProperty("amount").GetString());
        Assert.True(body.GetProperty("pegStablecoins").GetBoolean());
        Assert.Equal(address, body.GetProperty("destinationConfig").GetProperty("destinations")[0].GetProperty("identifier").GetString());
        var recipient = Assert.Single(body.GetProperty("feeConfig").GetProperty("recipients").EnumerateArray());
        Assert.Equal(address, recipient.GetProperty("walletAddress").GetString());
        Assert.Equal(0.002m, recipient.GetProperty("percentage").GetDecimal());
    }

    private sealed class FixtureTempProvider : Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    [Fact]
    public async Task BrokenDownloadLeavesNoSignerAndNeverSelectsACollectionAddress()
    {
        var store = await Seed(configured: true);
        var sdk = new FixtureSdk(address);
        var service = Service(sdk);
        var http = new DefaultHttpContext();
        http.SetStoreData(store);
        http.Request.Method = HttpMethods.Post;
        http.Response.Body = new BrokenDownload();
        var controller = new UIFireblocksWalletController(service)
        {
            ControllerContext = new ControllerContext { HttpContext = http, RouteData = new() }
        };
        var file = Assert.IsType<FileContentResult>(await controller.Generate("", EnvironmentId, Token, Passphrase));
        Assert.Equal("fireblocks-solana-wallet-v1.fbw", file.FileDownloadName);
        Assert.Contains("no-store", http.Response.Headers.CacheControl.ToString());
        Assert.DoesNotContain(address, Encoding.UTF8.GetString(file.FileContents));
        Assert.Throws<WalletSetupException>(() => WalletRecoveryPackage.Decrypt(file.FileContents, "incorrect fixture passphrase"));
        Assert.Equal(address, WalletRecoveryPackage.Decrypt(file.FileContents, Passphrase).Validate(EnvironmentId));
        await Assert.ThrowsAsync<IOException>(() => new FileContentResultExecutor(NullLoggerFactory.Instance).ExecuteAsync(controller.ControllerContext, file));
        Assert.Equal(1, sdk.Generations);
        Assert.Null(await Setting(store.Id, SettingName));
        Assert.Equal(await Snapshot(store.Id), Before(store));
    }

    [Fact]
    public async Task InvalidPackagesAndProviderFailuresNeverWriteSignerOrFlowSettings()
    {
        var store = await Seed(configured: true);
        var sdk = new FixtureSdk(address);
        var service = Service(sdk);
        var package = await service.GenerateAsync(store.Id, "", EnvironmentId, Token, Passphrase, default);
        var tampered = (byte[])package.Clone();
        tampered[^1] ^= 0x80;
        var unsupported = (byte[])package.Clone();
        unsupported[8]++;
        Assert.Contains("version", (await Reject(unsupported, EnvironmentId, Passphrase)).Message);
        Assert.Contains("authenticated", (await Reject(tampered, EnvironmentId, Passphrase)).Message);
        Assert.Contains("authenticated", (await Reject(package, EnvironmentId, "incorrect fixture passphrase")).Message);
        Assert.Contains("different", (await Reject(package, OtherEnvironment, Passphrase)).Message);
        Assert.Contains("UUID", (await Reject(package, "invalid", Passphrase)).Message);
        Assert.Contains("not a supported", (await Reject(WalletRecoveryPackage.Encrypt(Data(address, chain: "EVM"), Passphrase), EnvironmentId, Passphrase)).Message);
        var flow = TestData.Config();
        Assert.Contains("dedicated", (await Assert.ThrowsAsync<WalletSetupException>(() => service.ActivateAsync(
            store.Id, "", EnvironmentId, flow.ApiCredential, Passphrase, package, default))).Message);
        Assert.Contains("dedicated", (await Assert.ThrowsAsync<WalletSetupException>(() => service.GenerateAsync(
            store.Id, "", EnvironmentId, flow.WebhookSecret, Passphrase, default))).Message);
        Assert.Equal(0, sdk.Proofs);
        sdk.DenyProof = true;
        await Reject(package, EnvironmentId, Passphrase);
        Assert.Equal(1, sdk.Proofs);
        Assert.Null(await Setting(store.Id, SettingName));
        Assert.Equal(Before(store), await Snapshot(store.Id));

        Task<WalletSetupException> Reject(byte[] bytes, string environment, string passphrase) =>
            Assert.ThrowsAsync<WalletSetupException>(() => service.ActivateAsync(store.Id, "", environment, Token, passphrase, bytes, default));
    }

    [Fact]
    public async Task ActivationIsAtomicAndConflictsDoNotReplaceAnOwnerOrTransferItsRights()
    {
        var store = await Seed(configured: true);
        var other = await Seed(configured: true);
        var sdk = new FixtureSdk(address);
        var service = Service(sdk);
        var package = WalletRecoveryPackage.Encrypt(Data(address), Passphrase);
        var conflict = WalletRecoveryPackage.Encrypt(Data(otherAddress), Passphrase);
        await Activate(store.Id, package);
        var row = Assert.IsType<string>(await Setting(store.Id, SettingName));
        foreach (var secret in new[] { Passphrase, Token, Share, EnvironmentId, "fixture-wallet" })
            Assert.DoesNotContain(secret, row);
        Assert.Equal(address, (await service.GetStatusAsync(store.Id, default)).Address);
        Assert.Contains("already", (await Assert.ThrowsAsync<WalletSetupException>(() => Activate(store.Id, package))).Message);
        await Assert.ThrowsAsync<WalletSetupException>(() => Activate(store.Id, conflict));
        Assert.Contains("owner", (await Assert.ThrowsAsync<WalletSetupException>(() => Activate(other.Id, package))).Message);
        Assert.Equal(row, await Setting(store.Id, SettingName));
        Assert.Null(await Setting(other.Id, SettingName));
        Assert.Equal(Before(store), await Snapshot(store.Id));
        Assert.Equal(Before(other), await Snapshot(other.Id));
        Assert.Equal(2, sdk.Proofs); // once for the owner and once before checking cross-store uniqueness

        Task Activate(string id, byte[] bytes) => service.ActivateAsync(id, "", EnvironmentId, Token, Passphrase, bytes, default);
    }

    [Fact]
    public async Task ClearChangesOnlyLocalSignerAndRestoreWorksWithIndependentDatabaseAndKeyRing()
    {
        var store = await Seed(configured: true);
        var sdk = new FixtureSdk(address);
        var service = Service(sdk);
        var package = await service.GenerateAsync(store.Id, "", EnvironmentId, Token, Passphrase, default);
        await service.ActivateAsync(store.Id, "", EnvironmentId, Token, Passphrase, package, default);
        var status = await service.GetStatusAsync(store.Id, default);
        await Set(store.Id, "Fireblocks.TransactionHistory", "[\"fixture-history\"]");
        await Assert.ThrowsAsync<WalletSetupException>(() => service.ClearAsync(store.Id, status.BindingId, false, default));
        await Set(store.Id, "Fireblocks.VaultSweeps", "{\"Records\":[{\"State\":\"Submitting\"}]}");
        await Assert.ThrowsAsync<WalletSetupException>(() => service.ClearAsync(store.Id, status.BindingId, true, default));
        Assert.Equal(address, (await service.GetStatusAsync(store.Id, default)).Address);
        await Set(store.Id, "Fireblocks.VaultSweeps", "{\"Records\":[{\"State\":\"Completed\"}]}");
        await service.ClearAsync(store.Id, status.BindingId, true, default);
        Assert.False((await service.GetStatusAsync(store.Id, default)).HasLocalSetup);
        Assert.Contains("fixture-history", await Setting(store.Id, "Fireblocks.TransactionHistory"));
        Assert.Equal(Before(store), await Snapshot(store.Id));

        using var freshDatabase = new ResetDatabase();
        var freshStore = await Seed(configured: false, db: freshDatabase);
        var freshService = Service(new FixtureSdk(address), freshDatabase);
        await freshService.ActivateAsync(freshStore.Id, "", EnvironmentId, Token, Passphrase, package, default);
        Assert.Equal(address, (await freshService.GetStatusAsync(freshStore.Id, default)).Address);
        Assert.Equal(Before(freshStore), await Snapshot(freshStore.Id, freshDatabase));

        await service.ActivateAsync(store.Id, "", EnvironmentId, Token, Passphrase, package, default);
        await Assert.ThrowsAsync<WalletSetupException>(() => service.ClearAsync(store.Id, status.BindingId, true, default));
        Assert.Equal(address, (await service.GetStatusAsync(store.Id, default)).Address);
        var lostKeys = Service(new FixtureSdk(address));
        var unreadable = await lostKeys.GetStatusAsync(store.Id, default);
        Assert.True(unreadable.HasLocalSetup);
        Assert.Null(unreadable.Address);
        await lostKeys.ClearAsync(store.Id, unreadable.BindingId, true, default);
    }

    [Fact]
    public async Task ResetBlocksAnUnresolvedAttemptThenErasesSignerAndUsesANewGeneration()
    {
        var store = await Seed(configured: true);
        var other = await Seed(configured: true);
        var sdk = new FixtureSdk(address);
        var service = Service(sdk);
        var package = WalletRecoveryPackage.Encrypt(Data(address), Passphrase);
        await service.ActivateAsync(store.Id, null, EnvironmentId, Token, Passphrase, package, default);
        await service.ActivateAsync(other.Id, null, EnvironmentId, Token, Passphrase,
            WalletRecoveryPackage.Encrypt(Data(otherAddress), Passphrase), default);
        await using var attempts = database.CreateDbContext();
        var attempt = new FlowPaymentAttempt
        {
            Id = Guid.NewGuid().ToString("N"), StoreId = store.Id, InvoiceId = Guid.NewGuid().ToString("N"),
            State = FlowAttemptState.Creating, AttemptNumber = 1, RequestedUsd = 1m,
            CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            ApiEndpoint = "https://example.test", EnvironmentId = "fixture", CreationRequest = "{}"
        };
        attempts.PaymentAttempts.Add(attempt);
        await attempts.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => guard.ResetAsync(store.Id, true, true));
        Assert.Equal(address, (await service.GetStatusAsync(store.Id, default)).Address);
        attempt.State = FlowAttemptState.Failed;
        await attempts.SaveChangesAsync();
        await guard.ResetAsync(store.Id, true, true);
        var baseConfig = handler.ParsePaymentMethodConfig(Newtonsoft.Json.Linq.JToken.Parse((await Snapshot(store.Id)).Config!));
        Assert.True(baseConfig.UseBaseSepoliaTestnet);
        Assert.False((await Snapshot(store.Id)).Enabled);
        Assert.Null(await Setting(store.Id, SettingName));
        Assert.Contains("Base Sepolia", (await Assert.ThrowsAsync<WalletSetupException>(() =>
            service.ActivateAsync(store.Id, baseConfig.SetupId, EnvironmentId, Token, Passphrase, package, default))).Message);
        await guard.ResetAsync(store.Id, false, true);
        Assert.Null(await Setting(store.Id, SettingName));
        Assert.Contains("changed", (await Assert.ThrowsAsync<WalletSetupException>(() =>
            service.ActivateAsync(store.Id, null, EnvironmentId, Token, Passphrase, package, default))).Message);
        Assert.Equal(otherAddress, (await service.GetStatusAsync(other.Id, default)).Address);
        Assert.Equal(1, await attempts.PaymentAttempts.CountAsync(a => a.Id == attempt.Id));
    }

    [Fact]
    public async Task ResetDuringRemoteProofCannotBeUndoneByALateActivation()
    {
        var store = await Seed(configured: false);
        var sdk = new FixtureSdk(address);
        var service = Service(sdk);
        sdk.DuringProof = async () =>
        {
            await guard.ResetAsync(store.Id, true, true);
            await guard.ResetAsync(store.Id, false, true);
        };
        await Assert.ThrowsAsync<WalletSetupException>(() => service.ActivateAsync(store.Id, "", EnvironmentId, Token, Passphrase,
            WalletRecoveryPackage.Encrypt(Data(address), Passphrase), default));
        Assert.Null(await Setting(store.Id, SettingName));
        Assert.False((await Snapshot(store.Id)).Enabled);
    }

    private StoreWalletService Service(FixtureSdk sdk, ResetDatabase? db = null) => new(
        (db ?? database).Stores, db is null ? guard : new FireblocksStoreGuard(db.Stores, db, new HttpContextAccessor()),
        new EphemeralDataProtectionProvider(), sdk);

    private async Task<StoreData> Seed(bool configured, ResetDatabase? db = null)
    {
        var store = new StoreData { Id = Guid.NewGuid().ToString("N"), StoreName = "fixture", StoreWebsite = "", DerivationStrategies = "{}", StoreBlob = "{}" };
        if (configured) store.SetPaymentMethodConfig(handler.PaymentMethodId, TestData.Config().ToStorageToken(handler.Serializer));
        await using var context = (db ?? database).Stores.CreateContext();
        context.Stores.Add(store);
        await context.SaveChangesAsync();
        return store;
    }

    private async Task<(string? Config, bool Enabled)> Snapshot(string id, ResetDatabase? db = null)
    {
        await using var context = (db ?? database).Stores.CreateContext();
        return Before(await context.Stores.SingleAsync(store => store.Id == id));
    }

    private (string? Config, bool Enabled) Before(StoreData store)
    {
        var token = store.GetPaymentMethodConfig(handler.PaymentMethodId);
        var config = token is null ? null : handler.ParsePaymentMethodConfig(token).ToStorageToken(handler.Serializer).ToString();
        return (config, store.GetPaymentMethodConfig(handler.PaymentMethodId, onlyEnabled: true) is not null);
    }

    private async Task<string?> Setting(string storeId, string name)
    {
        await using var context = database.Stores.CreateContext();
        return (await context.StoreSettings.SingleOrDefaultAsync(s => s.StoreId == storeId && s.Name == name))?.Value;
    }

    private async Task Set(string storeId, string name, string json)
    {
        await using var context = database.Stores.CreateContext();
        var row = await context.StoreSettings.SingleOrDefaultAsync(s => s.StoreId == storeId && s.Name == name);
        if (row is null) context.StoreSettings.Add(new StoreSettingData { StoreId = storeId, Name = name, Value = json });
        else row.Value = json;
        await context.SaveChangesAsync();
    }

    private static WalletRecoveryData Data(string address, string chain = "SVM") => new()
    {
        EnvironmentId = EnvironmentId,
        WalletMetadata = JsonSerializer.SerializeToElement(new
        {
            accountAddress = address, chainName = chain, walletId = "fixture-wallet", thresholdSignatureScheme = "TWO_OF_TWO",
            externalServerKeySharesBackupInfo = new { fixture = "all metadata retained" }, futureField = "retained"
        }),
        ExternalServerKeyShares = JsonSerializer.SerializeToElement(new[] { new { secretShare = Share } })
    };

    private sealed class FixtureSdk(string address) : IDynamicWalletSdk
    {
        public bool IsInstalled => true;
        public int Proofs { get; private set; }
        public int Generations { get; private set; }
        public bool DenyProof { get; set; }
        public Func<Task>? DuringProof { get; set; }
        public Task<WalletRecoveryData> CreateAsync(string environment, string token, CancellationToken cancellationToken)
        {
            Assert.Equal(EnvironmentId, environment);
            Assert.Equal(Token, token);
            Generations++;
            return Task.FromResult(Data(address));
        }
        public async Task VerifyAsync(WalletRecoveryData wallet, string environment, string token, CancellationToken cancellationToken)
        {
            Assert.Equal(EnvironmentId, environment);
            Assert.Equal(Token, token);
            Assert.Equal("retained", wallet.WalletMetadata.GetProperty("futureField").GetString());
            Assert.Equal(Share, wallet.ExternalServerKeyShares[0].GetProperty("secretShare").GetString());
            Proofs++;
            if (DenyProof) throw new WalletSetupException("Fixture proof rejected");
            if (DuringProof is not null) await DuringProof();
        }
    }

    private sealed class BrokenDownload : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("Fixture client disconnected before accepting data");
    }
}
