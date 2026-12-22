using System.Diagnostics;
using System.Net;
using System.Text;
using BTCPayServer.Plugins.Fireblocks.Flow;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public class FlowApiClientTests
{
    [Fact]
    public async Task SendsCredentialOnlyAsBearerAndParsesHostedLink()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = Json("""{"flow":{"id":"flow-123","mode":"payment"},"paymentUrl":"https://pay.dynamic.test/?flow=abc"}""")
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var link = await client.CreatePaymentLinkAsync(TestData.Config(), Request());

        Assert.Equal("flow-123", link.FlowId);
        Assert.Equal("https://pay.dynamic.test/?flow=abc", link.PaymentUrl);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://app.dynamic.test/api/v0/server/env_test/payment-links", request.Uri);
        Assert.Equal("Bearer", request.CredentialScheme);
        Assert.Equal(TestData.Credential, request.Credential);
        Assert.Contains("\"currency\":\"USD\"", request.Body);
    }

    [Theory]
    [InlineData(false, 20)]
    [InlineData(true, 1)]
    [InlineData(true, 20)]
    public async Task HostedLinkWirePayloadKeepsDueAndUsesFractionalNumericFee(bool enabled, int bps)
    {
        var config = TestData.Config();
        config.MerchantFeeEnabled = enabled;
        config.MerchantFeeBasisPoints = bps;
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = Json("""{"flow":{"id":"flow-123","mode":"payment"},"paymentUrl":"https://pay.dynamic.test/flow"}""")
        });
        using var http = new HttpClient(handler);
        var client = new FlowApiClient(http);
        await client.CreatePaymentLinkAsync(config, FlowPaymentRequestFactory.Create(config, "invoice", "attempt", 2500.01m, 60));
        using var json = System.Text.Json.JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        var body = json.RootElement;
        Assert.Equal("2500.01", body.GetProperty("amount").GetString());
        Assert.True(body.GetProperty("pegStablecoins").GetBoolean());
        Assert.False(body.TryGetProperty("disableSwaps", out _));
        if (enabled)
        {
            var recipient = Assert.Single(body.GetProperty("feeConfig").GetProperty("recipients").EnumerateArray());
            Assert.Equal(config.SolanaDestinationAddress, recipient.GetProperty("walletAddress").GetString());
            Assert.Equal(System.Text.Json.JsonValueKind.Number, recipient.GetProperty("percentage").ValueKind);
            Assert.Equal(bps / 10000m, recipient.GetProperty("percentage").GetDecimal());
        }
        else Assert.False(body.TryGetProperty("feeConfig", out _));
    }

    [Fact]
    public async Task ReconciliationUsesBoundServerFlowRead()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json("""{"id":"flow-123","executionState":"initiated","settlementState":"none","riskState":"unknown"}""")
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var snapshot = await client.GetFlowAsync(TestData.Config(), "flow-123");

        Assert.Equal("flow-123", snapshot.Id);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://app.dynamic.test/api/v0/server/env_test/flow/flow-123", request.Uri);
        Assert.Equal(TestData.Credential, request.Credential);
        Assert.Equal(string.Empty, request.Body);
    }

    [Theory]
    [InlineData("""{"flow":{"id":"flow-123","settlement":{"transactionId":"\u0074est-flow-secret"}}}""")]
    [InlineData("""{"flow":{"id":"flow-123","settlement":{"transactionId":"%74est-flow-secret"}}}""")]
    public async Task ReconciliationRejectsEncodedCredentialInDecodedEvidence(string body)
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json(body)
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() =>
            client.GetFlowAsync(TestData.Config(), "flow-123"));

        Assert.Contains("credential material", exception.Message);
        Assert.DoesNotContain(TestData.Credential, exception.Message);
    }

    [Fact]
    public async Task ReconciliationChecksDecodedStringsBeforeJsonCanReescapeThem()
    {
        var config = TestData.Config();
        config.ApiCredential = "<test-flow-secret>";
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json("""{"flow":{"id":"flow-123","settlement":{"transactionId":"\u003Ctest-flow-secret\u003E"}}}""")
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() => client.GetFlowAsync(config, "flow-123"));

        Assert.Contains("credential material", exception.Message);
        Assert.DoesNotContain(config.ApiCredential, exception.Message);
    }

    [Fact]
    public async Task ReconciliationErrorRedactsWebhookSecretBeforeDiagnostics()
    {
        var config = TestData.Config();
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = Json("""{"error":"bad \u0074est-webhook-secret"}""")
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() => client.GetFlowAsync(config, "flow-123"));

        Assert.DoesNotContain(config.WebhookSecret, exception.Message);
        Assert.Contains("[redacted]", exception.Message);
    }

    [Fact]
    public async Task AllSecretsAreRedactedBeforeDiagnosticTruncation()
    {
        var config = TestData.Config();
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = Json($$"""{"error":"{{new string('x', 470)}}{{config.WebhookSecret}}"}""")
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() => client.GetFlowAsync(config, "flow-123"));

        Assert.DoesNotContain(config.WebhookSecret, exception.Message);
        Assert.DoesNotContain("test-webh", exception.Message);
    }

    [Fact]
    public async Task OverlappingSecretsCannotLeakSuffixes()
    {
        var config = TestData.Config();
        config.ApiCredential = "abcdefghijklmnop";
        config.WebhookSecret = "abcdefghijklmnop-private-tail";
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = Json($$"""{"error":"bad {{config.WebhookSecret}}"}""")
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() => client.GetFlowAsync(config, "flow-123"));

        Assert.Equal("Flow provider returned HTTP 400 ([redacted]).", exception.Message);
        Assert.DoesNotContain("private-tail", exception.Message);
    }

    [Fact]
    public async Task TransportErrorsSuppressOverlappingSecretsBeforeDownstreamDiagnostics()
    {
        var config = TestData.Config();
        config.ApiCredential = "abcdefghijklmnop";
        config.WebhookSecret = "abcdefghijklmnop-private-tail";
        var handler = new StubHttpHandler((_, _) =>
            throw new HttpRequestException($"bad {config.WebhookSecret}"));
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() => client.GetFlowAsync(config, "flow-123"));

        Assert.Equal("[redacted]", exception.Message);
        Assert.DoesNotContain("private-tail", exception.Message);
    }

    [Fact]
    public async Task ProviderErrorIsClearAndCredentialIsRedacted()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = Json($$"""{"code":"invalid_request","error":"bad token {{TestData.Credential}} Bearer {{TestData.Credential}}"}""")
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() =>
            client.CreatePaymentLinkAsync(TestData.Config(), Request()));

        Assert.False(exception.Uncertain);
        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        Assert.Contains("invalid_request", exception.Message);
        Assert.Contains("[redacted]", exception.Message);
        Assert.DoesNotContain(TestData.Credential, exception.Message);
    }

    [Fact]
    public async Task ServerFailureIsUncertain()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = Json("""{"error":"temporarily unavailable"}""")
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() =>
            client.CreatePaymentLinkAsync(TestData.Config(), Request()));

        Assert.True(exception.Uncertain);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
    }

    [Fact]
    public async Task TimeoutIsBoundedAndMarkedUncertain()
    {
        var handler = new StubHttpHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new UnreachableException();
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient, TimeSpan.FromMilliseconds(30));
        var stopwatch = Stopwatch.StartNew();

        var exception = await Assert.ThrowsAsync<FlowApiException>(() =>
            client.CreatePaymentLinkAsync(TestData.Config(), Request()));

        stopwatch.Stop();
        Assert.True(exception.Uncertain);
        Assert.Contains("did not respond", exception.Message);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), stopwatch.Elapsed.ToString());
    }

    [Fact]
    public async Task MalformedSuccessDoesNotInventABinding()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = Json("""{"flow":{"id":"flow-123"}}""")
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() =>
            client.CreatePaymentLinkAsync(TestData.Config(), Request()));

        Assert.True(exception.Uncertain);
        Assert.Contains("incomplete", exception.Message);
    }

    [Fact]
    public async Task SuccessContainingCredentialIsRejectedInsteadOfPersisted()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = Json($$"""{"flow":{"id":"flow-123","mode":"payment"},"paymentUrl":"https://pay.dynamic.test/?token={{TestData.Credential}}"}""")
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() =>
            client.CreatePaymentLinkAsync(TestData.Config(), Request()));

        Assert.True(exception.Uncertain);
        Assert.Contains("credential material", exception.Message);
        Assert.DoesNotContain(TestData.Credential, exception.Message);
    }

    [Fact]
    public async Task JsonEscapedCredentialInSuccessfulUrlIsRejected()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = Json("""{"flow":{"id":"flow-123","mode":"payment"},"paymentUrl":"https://pay.dynamic.test/?token=\u0074est-flow-secret"}""")
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() =>
            client.CreatePaymentLinkAsync(TestData.Config(), Request()));

        Assert.True(exception.Uncertain);
        Assert.Contains("credential material", exception.Message);
    }

    [Fact]
    public async Task UriEncodedCredentialInSuccessfulUrlIsRejected()
    {
        var config = TestData.Config();
        config.ApiCredential = "test flow/secret";
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = Json("""{"flow":{"id":"flow-123","mode":"payment"},"paymentUrl":"https://pay.dynamic.test/?token=test%20flow%2Fsecret"}""")
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() =>
            client.CreatePaymentLinkAsync(config, Request()));

        Assert.True(exception.Uncertain);
        Assert.Contains("credential material", exception.Message);
    }

    [Fact]
    public async Task PartiallyPercentEncodedCredentialInSuccessfulUrlIsRejected()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = Json("""{"flow":{"id":"flow-123","mode":"payment"},"paymentUrl":"https://pay.dynamic.test/?token=%74est-flow-secret"}""")
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() =>
            client.CreatePaymentLinkAsync(TestData.Config(), Request()));

        Assert.True(exception.Uncertain);
        Assert.Contains("credential material", exception.Message);
    }

    [Fact]
    public async Task PartiallyPercentEncodedCredentialInErrorIsSuppressed()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = Json("""{"error":"bad %74est-flow-secret"}""")
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() =>
            client.CreatePaymentLinkAsync(TestData.Config(), Request()));

        Assert.DoesNotContain(TestData.Credential, exception.Message);
        Assert.DoesNotContain("%74est-flow-secret", exception.Message);
        Assert.Contains("[redacted]", exception.Message);
    }

    [Fact]
    public async Task ProductionRejectsInsecureReturnedPaymentUrl()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = Json("""{"flow":{"id":"flow-123","mode":"payment"},"paymentUrl":"http://pay.example/charge"}""")
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() =>
            client.CreatePaymentLinkAsync(TestData.Config(), Request()));

        Assert.True(exception.Uncertain);
        Assert.Contains("non-HTTPS", exception.Message);
    }

    [Fact]
    public async Task LocalFakeModeAcceptsLoopbackReturnedPaymentUrl()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = Json("""{"flow":{"id":"flow-123","mode":"payment"},"paymentUrl":"http://localhost:14143/pay?flow=abc"}""")
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient, allowLocalEndpoints: true);

        var link = await client.CreatePaymentLinkAsync(TestData.Config(), Request());

        Assert.Equal("http://localhost:14143/pay?flow=abc", link.PaymentUrl);
    }

    [Fact]
    public async Task NonJsonErrorNeverEchoesResponseBody()
    {
        var body = new string('x', 242) + TestData.Credential + new string('y', 300);
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(body)
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() =>
            client.CreatePaymentLinkAsync(TestData.Config(), Request()));

        Assert.DoesNotContain(TestData.Credential, exception.Message);
        Assert.DoesNotContain(TestData.Credential[..14], exception.Message);
        Assert.Contains("unrecognized provider error response", exception.Message);
    }

    [Fact]
    public async Task LongJsonErrorIsParsedAndRedactedBeforeAnyTruncation()
    {
        var body = $$"""{"error":"bad \u0074est-flow-secret","padding":"{{new string('x', 600)}}"}""";
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = Json(body)
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() =>
            client.CreatePaymentLinkAsync(TestData.Config(), Request()));

        Assert.DoesNotContain(TestData.Credential, exception.Message);
        Assert.DoesNotContain("\\u0074est-flow-secret", exception.Message);
        Assert.Contains("[redacted]", exception.Message);
    }

    [Fact]
    public async Task StructuredErrorWithUnexpectedTypesRetainsDefiniteStatus()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = Json("""{"error":{"message":"invalid destination"},"code":422}""")
        });
        using var httpClient = new HttpClient(handler);
        var client = new FlowApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<FlowApiException>(() =>
            client.CreatePaymentLinkAsync(TestData.Config(), Request()));

        Assert.False(exception.Uncertain);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, exception.StatusCode);
    }

    [Fact]
    public void RedactionCoversCredentialAndAuthorizationText()
    {
        var redacted = FlowApiClient.Redact(
            $"token={TestData.Credential}; Authorization: Bearer another-secret", TestData.Credential);

        Assert.Equal("token=[redacted]; Authorization: Bearer [redacted]", redacted);
    }

    private static FlowPaymentLinkRequest Request() =>
        FlowPaymentRequestFactory.Create(TestData.Config(), "invoice", "attempt", 5m, 300);

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private sealed record CapturedRequest(
        HttpMethod Method,
        string Uri,
        string? CredentialScheme,
        string? Credential,
        string Body);

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _response;

        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> response)
            : this((request, _) => Task.FromResult(response(request)))
        {
        }

        public StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response)
        {
            _response = response;
        }

        public List<CapturedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri!.AbsoluteUri,
                request.Headers.Authorization?.Scheme,
                request.Headers.Authorization?.Parameter,
                body));
            return await _response(request, cancellationToken);
        }
    }
}
