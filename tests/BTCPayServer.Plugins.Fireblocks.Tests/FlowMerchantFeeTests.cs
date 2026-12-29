using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using BTCPayServer;
using AuthenticationSchemes = BTCPayServer.Abstractions.Constants.AuthenticationSchemes;
using BTCPayServer.Client;
using BTCPayServer.Controllers.Greenfield;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Controllers;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using BTCPayServer.Plugins.Fireblocks.Payments;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Binders;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public sealed class FlowMerchantFeeTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly FireblocksPaymentMethodHandler handler = new(null!);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultAndLegacyStoresStayOffUntilExplicitlyEnabled(bool legacy)
    {
        var store = new StoreData { Id = "owner" };
        if (legacy)
        {
            var token = (JObject)TestData.Config().ToStorageToken(handler.Serializer);
            token.Remove("merchantFeeEnabled");
            token.Remove("merchantFeeBasisPoints");
            store.SetPaymentMethodConfig(handler.PaymentMethodId, token);
        }
        var controller = Controller(store);
        var view = Assert.IsType<ViewResult>(await controller.Configure());
        var model = Assert.IsType<FireblocksStoreConfigViewModel>(view.Model);
        Assert.False(model.MerchantFeeEnabled);
        Assert.Equal(20, model.MerchantFeeBasisPoints);
        Assert.Equal(0m, model.EffectiveMerchantFeePercentage);
        var posted = Model(TestData.Config());
        Assert.IsType<RedirectToActionResult>(await controller.Configure(posted));
        Assert.False(Saved(store).MerchantFeeEnabled);
        posted.MerchantFeeEnabled = true;
        Assert.IsType<RedirectToActionResult>(await controller.Configure(posted));
        Assert.True(Saved(store).MerchantFeeEnabled);
        posted.PaymentExpiryMinutes = 30;
        posted.ApiCredential = null;
        posted.WebhookSecret = null;
        Assert.IsType<RedirectToActionResult>(await controller.Configure(posted));
        var reopened = Assert.IsType<FireblocksStoreConfigViewModel>(Assert.IsType<ViewResult>(await controller.Configure()).Model);
        Assert.True(reopened.MerchantFeeEnabled);
        Assert.Equal(20, reopened.MerchantFeeBasisPoints);
        Assert.Equal(0.2m, reopened.EffectiveMerchantFeePercentage);
        Assert.Equal(TestData.Config().SolanaDestinationAddress, reopened.SolanaDestinationAddress);
        Assert.Equal(TestData.Credential, Saved(store).ApiCredential);
        posted.MerchantFeeBasisPoints = 0;
        Assert.IsType<RedirectToActionResult>(await controller.Configure(posted));
        Assert.False(Saved(store).MerchantFeeEnabled);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(21, false)]
    [InlineData(20, true)]
    public async Task InvalidFeeOrTestnetEnableLeavesSettingsUnchanged(int bps, bool testnet)
    {
        var config = TestData.Config();
        config.UseBaseSepoliaTestnet = testnet;
        if (testnet) config.SolanaDestinationAddress = "0x1111111111111111111111111111111111111111";
        var store = new StoreData { Id = "owner" };
        store.SetPaymentMethodConfig(handler.PaymentMethodId, config.ToStorageToken(handler.Serializer));
        var before = store.GetPaymentMethodConfig(handler.PaymentMethodId)!.ToString();
        var model = Model(config);
        model.MerchantFeeEnabled = true;
        model.MerchantFeeBasisPoints = bps;
        var controller = Controller(store);
        Assert.IsType<ViewResult>(await controller.Configure(model));
        Assert.False(controller.ModelState.IsValid);
        Assert.Equal(before, store.GetPaymentMethodConfig(handler.PaymentMethodId)!.ToString());
        var validation = Validation(config.ToStorageToken(handler.Serializer), config);
        ((JObject)validation.Config)["merchantFeeEnabled"] = true;
        ((JObject)validation.Config)["merchantFeeBasisPoints"] = bps;
        await handler.ValidatePaymentMethodConfig(validation);
        Assert.False(validation.ModelState.IsValid);
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("20.0")]
    [InlineData("\"20\"")]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("2147483648")]
    public void ApiRejectsNonIntegerOrOverflowRatherThanRounding(string value)
    {
        var config = (JObject)TestData.Config().ToStorageToken(handler.Serializer);
        config["merchantFeeBasisPoints"] = JToken.Parse(value);
        Assert.ThrowsAny<Exception>(() => handler.ParsePaymentMethodConfig(config));
    }

    [Theory]
    [InlineData("\"MerchantFeeBasisPoints\":1,\"merchantFeeBasisPoints\":1.5")]
    [InlineData("\"merchantFeeBasisPoints\":1.5,\"MerchantFeeBasisPoints\":1")]
    [InlineData("\"MerchantFeeBasisPoints\":20,\"merchantFeeBasisPoints\":1")]
    [InlineData("\"merchantfeebasispoints\":1,\"MERCHANTFEEBASISPOINTS\":1.5")]
    public void ApiRejectsCaseVariantDuplicateFeeFields(string fields)
    {
        var token = JObject.Parse("{" + fields + "}");
        Assert.Throws<FormatException>(() => handler.ParsePaymentMethodConfig(token));
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("not-a-number")]
    [InlineData("2147483648")]
    public async Task FormBinderRejectsNonIntegerOrOverflow(string value)
    {
        var metadata = new EmptyModelMetadataProvider().GetMetadataForType(typeof(int));
        var action = new ActionContext(new DefaultHttpContext(), new Microsoft.AspNetCore.Routing.RouteData(),
            new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor(), new ModelStateDictionary());
        var context = DefaultModelBindingContext.CreateBindingContext(action,
            new FormValueProvider(BindingSource.Form, new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
            {
                ["MerchantFeeBasisPoints"] = value
            }), CultureInfo.InvariantCulture), metadata, null, "MerchantFeeBasisPoints");
        await new SimpleTypeModelBinder(typeof(int), NullLoggerFactory.Instance).BindModelAsync(context);
        Assert.False(context.ModelState.IsValid);
        Assert.False(context.Result.IsModelSet);
    }

    [Fact]
    public async Task ApiNormalEditsPreserveOnlyTheOwningStoresChoiceAndIgnoreRecipientOverrides()
    {
        var owner = TestData.Config();
        owner.MerchantFeeEnabled = true;
        owner.MerchantFeeBasisPoints = 7;
        var posted = (JObject)TestData.Config().ToStorageToken(handler.Serializer);
        posted.Remove("merchantFeeEnabled");
        posted.Remove("merchantFeeBasisPoints");
        posted["merchantFeeRecipient"] = "attacker";
        posted["feeConfig"] = JObject.Parse("""{"recipients":[{"walletAddress":"attacker","percentage":0.9}]}""");
        var ownContext = Validation(posted, owner);
        await handler.ValidatePaymentMethodConfig(ownContext);
        Assert.True(ownContext.ModelState.IsValid);
        var saved = handler.ParsePaymentMethodConfig(ownContext.Config);
        Assert.True(saved.MerchantFeeEnabled);
        Assert.Equal(7, saved.MerchantFeeBasisPoints);
        var fee = FlowPaymentRequestFactory.Create(saved, "invoice", "attempt", 25m, 60).FeeConfig!;
        Assert.Equal(saved.SolanaDestinationAddress, Assert.Single(fee.Recipients).WalletAddress);
        Assert.Equal(0.0007m, fee.Recipients[0].Percentage);
        Assert.Null(ownContext.Config["feeConfig"]);
        var otherContext = Validation(posted, null);
        await handler.ValidatePaymentMethodConfig(otherContext);
        Assert.True(otherContext.ModelState.IsValid);
        Assert.False(handler.ParsePaymentMethodConfig(otherContext.Config).MerchantFeeEnabled);
    }

    [Fact]
    public async Task StoreScopedSaveAndSameInvoiceLinksDoNotShareFeeOrDestination()
    {
        var owner = new StoreData { Id = "owner" };
        var other = new StoreData { Id = "other" };
        var firstModel = Model(TestData.Config());
        firstModel.MerchantFeeEnabled = true;
        var secondModel = Model(TestData.Config());
        secondModel.SolanaDestinationAddress = "So11111111111111111111111111111111111111112";
        Assert.IsType<RedirectToActionResult>(await Controller(owner).Configure(firstModel));
        Assert.IsType<RedirectToActionResult>(await Controller(other).Configure(secondModel));
        var otherBefore = other.GetPaymentMethodConfig(handler.PaymentMethodId)!.ToString();
        firstModel.MerchantFeeBasisPoints = 10;
        Assert.IsType<RedirectToActionResult>(await Controller(owner).Configure(firstModel));
        Assert.Equal(otherBefore, other.GetPaymentMethodConfig(handler.PaymentMethodId)!.ToString());
        Assert.False(Saved(other).MerchantFeeEnabled);
        var factory = TestDbContextFactory.Create();
        using var connection = factory.OwnedConnection;
        var client = new FakeFlowApiClient();
        client.Returns(new FlowPaymentLink("flow-owner", "https://pay.dynamic.test/owner", null));
        client.Returns(new FlowPaymentLink("flow-other", "https://pay.dynamic.test/other", null));
        var service = new FlowPaymentService(new FlowPaymentAttemptRepository(factory), client, new FakeTimeProvider(Now), receiptVerifier: new FakeReceiptVerifier());
        var ownLink = await service.CreateOrGetPaymentLinkAsync(owner.Id, "same-invoice", 25m, Now.AddMinutes(15), Saved(owner));
        var otherLink = await service.CreateOrGetPaymentLinkAsync(other.Id, "same-invoice", 25m, Now.AddMinutes(15), Saved(other));
        var ownBody = JObject.Parse(ownLink.CreationRequest);
        var otherBody = JObject.Parse(otherLink.CreationRequest);
        Assert.Equal(0.001m, (decimal)ownBody["feeConfig"]!["recipients"]![0]!["percentage"]!);
        Assert.Equal(firstModel.SolanaDestinationAddress, (string?)ownBody["feeConfig"]!["recipients"]![0]!["walletAddress"]);
        Assert.Null(otherBody["feeConfig"]);
        Assert.Equal(secondModel.SolanaDestinationAddress, (string?)otherBody["destinationConfig"]!["destinations"]![0]!["identifier"]);
        Assert.NotEqual(ownLink.Id, otherLink.Id);
    }

    [Fact]
    public void SettingsEntryPointsKeepStoreAdminAndAntiforgeryAuthorization()
    {
        Assert.Contains(typeof(UIFireblocksController).GetCustomAttributes<AuthorizeAttribute>(), a =>
            a.Policy == Policies.CanModifyStoreSettings && a.AuthenticationSchemes == AuthenticationSchemes.Cookie);
        Assert.NotNull(typeof(UIFireblocksController).GetMethod(nameof(UIFireblocksController.Configure), [typeof(FireblocksStoreConfigViewModel)])!
            .GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
        Assert.Contains(typeof(GreenfieldStorePaymentMethodsController).GetMethod("UpdateStorePaymentMethod")!
            .GetCustomAttributes<AuthorizeAttribute>(), a => a.Policy == Policies.CanModifyStoreSettings);
        Assert.DoesNotContain(typeof(UIFireblocksController).GetCustomAttributes(), a => a is AllowAnonymousAttribute);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SettingsChangesNeverRewriteInFlightOrLegacyRequests(bool legacy)
    {
        var factory = TestDbContextFactory.Create();
        using var connection = factory.OwnedConnection;
        var repository = new FlowPaymentAttemptRepository(factory);
        var client = new FakeFlowApiClient();
        client.Returns(new FlowPaymentLink("flow-1", "https://pay.dynamic.test/1", null));
        client.Returns(new FlowPaymentLink("flow-2", "https://pay.dynamic.test/2", null));
        var service = new FlowPaymentService(repository, client, new FakeTimeProvider(Now), receiptVerifier: new FakeReceiptVerifier());
        var config = TestData.Config();
        config.MerchantFeeEnabled = !legacy;
        var first = await service.CreateOrGetPaymentLinkAsync("owner", "invoice", 25m, Now.AddMinutes(15), config);
        if (legacy)
        {
            var json = JObject.Parse(first.CreationRequest);
            json.Remove("pegStablecoins");
            json.Remove("feeConfig");
            first.CreationRequest = json.ToString();
            // Seed a pre-upgrade row directly; repository updates deliberately cannot rewrite snapshots.
            await using var db = factory.CreateDbContext();
            (await db.PaymentAttempts.FindAsync(first.Id))!.CreationRequest = first.CreationRequest;
            await db.SaveChangesAsync();
        }
        var original = first.CreationRequest;
        config.MerchantFeeEnabled = legacy;
        config.MerchantFeeBasisPoints = 1;
        config.SolanaDestinationAddress = "So11111111111111111111111111111111111111112";
        var restarted = new FlowPaymentService(repository, client, new FakeTimeProvider(Now), receiptVerifier: new FakeReceiptVerifier());
        var reused = await restarted.CreateOrGetPaymentLinkAsync("owner", "invoice", 25m, Now.AddMinutes(15), config);
        Assert.Equal(first.Id, reused.Id);
        Assert.Equal(original, reused.CreationRequest);
        Assert.Single(client.Requests);
        var next = await restarted.CreateOrGetPaymentLinkAsync("owner", "new-invoice", 25m, Now.AddMinutes(15), config);
        var nextBody = JObject.Parse(next.CreationRequest);
        Assert.True((bool)nextBody["pegStablecoins"]!);
        Assert.Equal(legacy, nextBody["feeConfig"] is not null);
        Assert.Equal(original, (await repository.GetLatestAsync("owner", "invoice"))!.CreationRequest);
        Assert.Null(await repository.GetLatestAsync("other", "invoice"));
        var roundTrip = JsonSerializer.Deserialize<FlowPaymentLinkRequest>(original)!;
        Assert.True(FlowPaymentRequestFactory.TryGetProfile(roundTrip, out _));
        Assert.Equal(legacy ? null : true, roundTrip.PegStablecoins);
    }

    [Fact]
    public async Task ProviderRejectionNeverRetriesWithoutRequestedSettings()
    {
        var factory = TestDbContextFactory.Create();
        using var connection = factory.OwnedConnection;
        var client = new FakeFlowApiClient();
        client.Throws(new FlowApiException("unsupported fee recipient", false, HttpStatusCode.UnprocessableEntity));
        var config = TestData.Config();
        config.MerchantFeeEnabled = true;
        var repository = new FlowPaymentAttemptRepository(factory);
        var service = new FlowPaymentService(repository, client, new FakeTimeProvider(Now), receiptVerifier: new FakeReceiptVerifier());
        await Assert.ThrowsAsync<FlowPaymentCreationException>(() => service.CreateOrGetPaymentLinkAsync(
            "owner", "invoice", 25m, Now.AddMinutes(15), config));
        var request = Assert.Single(client.Requests);
        Assert.True(request.PegStablecoins);
        Assert.Equal(0.002m, Assert.Single(request.FeeConfig!.Recipients).Percentage);
        var failed = Assert.Single(await repository.ListAsync("owner", "invoice"));
        Assert.Equal(FlowAttemptState.Failed, failed.State);
        Assert.Equal("25.00", JObject.Parse(failed.CreationRequest)["amount"]);
    }

    private FireblocksStoreConfig Saved(StoreData store) => handler.ParsePaymentMethodConfig(store.GetPaymentMethodConfig(handler.PaymentMethodId)!);

    private static FireblocksStoreConfigViewModel Model(FireblocksStoreConfig config) => new()
    {
        Enabled = true, UseBaseSepoliaTestnet = config.UseBaseSepoliaTestnet,
        EnvironmentId = config.EnvironmentId, ApiEndpoint = config.ApiEndpoint,
        ApiCredential = config.ApiCredential, WebhookSecret = config.WebhookSecret,
        HostedPaymentBaseUrl = config.HostedPaymentBaseUrl, SolanaDestinationAddress = config.SolanaDestinationAddress,
        MerchantFeeEnabled = config.MerchantFeeEnabled, MerchantFeeBasisPoints = config.MerchantFeeBasisPoints
    };

    private PaymentMethodConfigValidationContext Validation(JToken posted, FireblocksStoreConfig? previous) => new(
        null!, new ModelStateDictionary(), posted, new ClaimsPrincipal(), previous?.ToStorageToken(handler.Serializer), new StoreData { Id = "owner" });

    private UIFireblocksController Controller(StoreData store)
    {
        var http = new DefaultHttpContext();
        http.SetStoreData(store);
        return new UIFireblocksController(new Writer(), handler, new ConfigurationBuilder().Build())
        {
            ControllerContext = new ControllerContext { HttpContext = http, RouteData = new() },
            TempData = new TempDataDictionary(http, new TempProvider())
        };
    }

    private sealed class Writer : IStoreConfigurationWriter
    {
        public Task Update(StoreData store) => Task.CompletedTask;
    }

    private sealed class TempProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
