using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

internal static class TestData
{
    public const string Credential = "test-flow-secret";

    public static FireblocksStoreConfig Config() => new()
    {
        EnvironmentId = "env_test",
        ApiEndpoint = "https://app.dynamic.test/api/v0",
        ApiCredential = Credential,
        WebhookSecret = "test-webhook-secret",
        HostedPaymentBaseUrl = "https://pay.dynamic.test",
        SolanaDestinationAddress = FireblocksStoreConfig.UsdcMint,
        PaymentExpiryMinutes = 15
    };
}

internal sealed class FakeFlowApiClient : IFlowApiClient
{
    private readonly Queue<Func<FlowPaymentLinkRequest, Task<FlowPaymentLink>>> _responses = new();

    public List<FlowPaymentLinkRequest> Requests { get; } = new();

    public void Returns(FlowPaymentLink response) => _responses.Enqueue(_ => Task.FromResult(response));

    public void Throws(FlowApiException exception) => _responses.Enqueue(_ => Task.FromException<FlowPaymentLink>(exception));

    public Func<string, Task<FlowSnapshot>>? FlowHandler { get; set; }
    public List<string> FlowRequests { get; } = [];

    public Task<FlowSnapshot> GetFlowAsync(
        FireblocksStoreConfig config,
        string flowId,
        CancellationToken cancellationToken = default)
    {
        FlowRequests.Add(flowId);
        return FlowHandler is null
            ? throw new InvalidOperationException("No fake Flow reconciliation response configured.")
            : FlowHandler(flowId);
    }

    public Task<FlowPaymentLink> CreatePaymentLinkAsync(
        FireblocksStoreConfig config,
        FlowPaymentLinkRequest request,
        CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        if (_responses.Count == 0)
            throw new InvalidOperationException("No fake Flow response configured.");
        return _responses.Dequeue()(request);
    }
}

// Existing Flow policy tests inject receipt evidence explicitly; dedicated RPC tests
// below exercise the real parser/transport with synthetic finalized transactions.
internal sealed class FakeReceiptVerifier : ISolanaReceiptVerifier
{
    public ReceiptReason? ConfigurationError { get; set; }
    public Func<SolanaReceiptRequest, SolanaReceiptObservation>? Handler { get; set; }
    public int Calls { get; private set; }
    public Task<SolanaReceiptObservation> VerifyAsync(SolanaReceiptRequest request, CancellationToken cancellationToken = default)
    {
        Calls++;
        return Task.FromResult(Handler?.Invoke(request) ?? new SolanaReceiptObservation(ReceiptVerificationState.Verified,
            ReceiptReason.FinalizedReceipt, request.AmountAtomic, Proof(request)));
    }
    public static SolanaReceiptProof Proof(SolanaReceiptRequest request) => new(request, SolanaReceiptProof.Mainnet,
        SolanaAddress.AssociatedTokenAccount(request.Destination), request.AmountAtomic, 42, request.CreatedAt.AddSeconds(3));
    public static SolanaReceiptProof Proof(FlowPaymentAttempt attempt, FlowSettlementEvidence evidence) => Proof(SolanaReceiptRequest.Create(attempt, evidence));
    public static SolanaReceiptProof ReservationProof(FlowPaymentAttempt attempt)
    {
        FlowPaymentAttemptRepository.TryProfile(attempt, out _, out var destination);
        return Proof(attempt, new FlowSettlementEvidence(attempt.SettlementTransactionId!, "", attempt.SettlementAmountAtomic!,
            attempt.SettlementAmount!.Value, default, destination, attempt.SettlementCompletedAt));
    }
}

internal sealed class TestHostApplicationLifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime, IDisposable
{
    private readonly CancellationTokenSource started = new(), stopping = new(), stopped = new();
    public TaskCompletionSource WaitingForStart { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken ApplicationStarted { get { WaitingForStart.TrySetResult(); return started.Token; } }
    public CancellationToken ApplicationStopping => stopping.Token;
    public CancellationToken ApplicationStopped => stopped.Token;
    public void Start() => started.Cancel();
    public void StopApplication() { stopping.Cancel(); stopped.Cancel(); }
    public void Dispose() { started.Dispose(); stopping.Dispose(); stopped.Dispose(); }
}

internal sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; private set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan duration) => Now += duration;
}

internal sealed class TestDbContextFactory(
    DbContextOptions<FireblocksDbContext> options,
    SqliteConnection? ownedConnection = null) : IDbContextFactory<FireblocksDbContext>
{
    public SqliteConnection? OwnedConnection { get; } = ownedConnection;

    public FireblocksDbContext CreateDbContext() => new(options);

    public static TestDbContextFactory Create()
    {
        // Conditional settlement updates require relational semantics; EF InMemory
        // cannot model the PostgreSQL compare-and-set guarantees under test.
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<FireblocksDbContext>()
            .UseSqlite(connection)
            .Options;
        using (var context = new FireblocksDbContext(options))
            context.Database.EnsureCreated();
        return new TestDbContextFactory(options, connection);
    }
}
