using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Flow;
using Microsoft.Extensions.Configuration;
using NBitcoin.DataEncoders;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

internal static class ReceiptFixture
{
    public static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    public static string Address(byte value) => Encoders.Base58.EncodeData(Enumerable.Repeat(value, 32).ToArray());
    public static string Signature(byte value = 7) => Encoders.Base58.EncodeData(Enumerable.Repeat(value, 64).ToArray());
    public static SolanaReceiptRequest Request(string amount = "25000000", byte owner = 3) =>
        new("attempt", "immutable-binding", Signature(), Address(owner), amount, Now.AddMinutes(-5));

    public static JsonObject Transaction(SolanaReceiptRequest request, bool versioned = false, bool inner = false)
    {
        var owner = Address(2);
        var destination = SolanaAddress.AssociatedTokenAccount(request.Destination);
        var source = SolanaAddress.AssociatedTokenAccount(owner);
        var recipientIndex = versioned ? 5 : 2;
        var mintIndex = versioned ? 2 : 3;
        var programIndex = versioned ? 3 : 4;
        var routerIndex = versioned ? 4 : 5;
        var keys = versioned
            ? new[] { owner, source, FireblocksStoreConfig.UsdcMint, SolanaAddress.TokenProgram, Address(6) }
            : new[] { owner, source, destination, FireblocksStoreConfig.UsdcMint, SolanaAddress.TokenProgram, Address(6) };
        var data = new byte[10]; data[0] = 12;
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(1), ulong.Parse(request.AmountAtomic)); data[9] = 6;
        var transfer = new { programIdIndex = programIndex, accounts = new[] { 1, mintIndex, recipientIndex, 0 }, data = Encoders.Base58.EncodeData(data) };
        object Balance(int index, string holder, ulong amount) => new { accountIndex = index,
            mint = FireblocksStoreConfig.UsdcMint, owner = holder, programId = SolanaAddress.TokenProgram,
            uiTokenAmount = new { amount = amount.ToString(System.Globalization.CultureInfo.InvariantCulture), decimals = 6 } };
        var claimed = ulong.Parse(request.AmountAtomic);
        var result = JsonSerializer.SerializeToNode(new
        {
            slot = 123456L, blockTime = Now.AddMinutes(-1).ToUnixTimeSeconds(),
            transaction = new { signatures = new[] { request.Signature }, message = new
            {
                accountKeys = keys,
                addressTableLookups = versioned ? new object[] { new { accountKey = Address(9), writableIndexes = new[] { 0 }, readonlyIndexes = Array.Empty<int>() } } : Array.Empty<object>(),
                instructions = inner ? new object[] { new { programIdIndex = routerIndex, accounts = new[] { 1, recipientIndex }, data = "" } } : new object[] { transfer }
            } },
            meta = new { err = (object?)null,
                loadedAddresses = new { writable = versioned ? new[] { destination } : Array.Empty<string>(), @readonly = Array.Empty<string>() },
                preTokenBalances = new[] { Balance(1, owner, claimed), Balance(recipientIndex, request.Destination, 0) },
                postTokenBalances = new[] { Balance(1, owner, 0), Balance(recipientIndex, request.Destination, claimed) },
                innerInstructions = inner ? new object[] { new { index = 0, instructions = new[] { transfer } } } : Array.Empty<object>()
            }
        })!.AsObject();
        result["version"] = versioned ? JsonValue.Create(0) : JsonValue.Create("legacy");
        return result;
    }

    public static void MovementFault(JsonObject tx, string fault)
    {
        switch (fault)
        {
            case "token2022": tx["transaction"]!["message"]!["accountKeys"]![4] = "TokenzQdBNbLqP5VEhdkAS6EPFLC1PHnBqCXEpPxuEb"; break;
            case "instructionAmount":
                var instruction = tx["transaction"]!["message"]!["instructions"]![0]!;
                var data = Encoders.Base58.DecodeData(instruction["data"]!.GetValue<string>());
                BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(1), 24999999);
                instruction["data"] = Encoders.Base58.EncodeData(data); break;
            case "unrelatedDelta":
                tx["transaction"]!["message"]!["accountKeys"]!.AsArray().Add(Address(8));
                foreach (var name in new[] { "preTokenBalances", "postTokenBalances" })
                {
                    var balances = tx["meta"]![name]!.AsArray(); var extra = balances[1]!.DeepClone();
                    extra["accountIndex"] = 6; extra["owner"] = Address(9);
                    extra["uiTokenAmount"]!["amount"] = name == "preTokenBalances" ? "10" : "11";
                    balances.Add(extra);
                }
                break;
            default: throw new ArgumentException(nameof(fault));
        }
    }

    public static SolanaReceiptVerifier Verifier(HttpMessageHandler handler, string? url = "https://rpc.example.test/private-path?api-key=never-log-this", TimeProvider? clock = null) =>
        new(new HttpClient(handler), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["FIREBLOCKS_SOLANA_RECEIPT_RPC_URL"] = url }).Build(), clock ?? new FakeTimeProvider(Now));

    internal sealed class Rpc(JsonNode transaction, string? mutation = null) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public List<string> Methods { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("rpc.example.test", request.RequestUri!.Host);
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            var method = body["method"]!.GetValue<string>(); Methods.Add(method);
            Assert.True(ct.CanBeCanceled);
            if (mutation == "versionError") return new(HttpStatusCode.OK) { Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"code\":-32015,\"message\":\"never-log-this\"}}") };
            if (mutation == "duplicateJson") return new(HttpStatusCode.OK) { Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"id\":1,\"result\":null}") };
            if (mutation == "outage") throw new HttpRequestException("sensitive-url-token-and-payload");
            if (mutation == "streamOutage") return new(HttpStatusCode.OK) { Content = new FailingContent() };
            if (mutation == "timeout") throw new TaskCanceledException("sensitive-url-token-and-payload");
            if (mutation == "redirect") return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://untrusted.test") } };
            if (mutation == "oversize") return new(HttpStatusCode.OK) { Content = new StringContent(new string('x', 512 * 1024 + 1)) };
            object? result = method switch
            {
                "getGenesisHash" => mutation == "network" ? "devnet" : SolanaReceiptProof.Mainnet,
                "getSignatureStatuses" => new { value = new object?[] { mutation == "missing" ? null : new {
                    confirmationStatus = mutation == "finality" ? "confirmed" : "finalized", slot = 123456L, err = (object?)null } } },
                "getTransaction" => mutation == "pruned" ? null : transaction,
                _ => throw new InvalidOperationException()
            };
            if (method == "getTransaction")
            {
                Assert.Equal("finalized", body["params"]![1]!["commitment"]!.GetValue<string>());
                Assert.Equal("json", body["params"]![1]!["encoding"]!.GetValue<string>());
                Assert.Equal(1, body["params"]![1]!["maxSupportedTransactionVersion"]!.GetValue<int>());
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, result })) };
        }
    }
    private sealed class FailingContent : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new IOException("sensitive-stream-data");
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new FailingStream());
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken ct) => CreateContentReadStreamAsync();
    }
    private sealed class FailingStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            ValueTask.FromException<int>(new IOException("sensitive-stream-data"));
    }
}

public sealed class SolanaReceiptVerifierTests
{
    [Theory]
    [InlineData("11111111111111111111111111111111", "HJt8Tjdsc9ms9i4WCZEzhzr4oyf3ANcdzXrNdLPFqm3M")]
    [InlineData("So11111111111111111111111111111111111111112", "DHe62eeQVEnNK7vg5xUpDkJm7tuqHadjhvmPRFBG9UPo")]
    [InlineData(FireblocksStoreConfig.UsdcMint, "7Sa6JgAHBKWiEkqW3tJu3umYtSDxcouhRurwQeN1589X")]
    public void CanonicalAtaMatchesIndependentSdkVectors(string owner, string expected) => Assert.Equal(expected, SolanaAddress.AssociatedTokenAccount(owner));

    [Theory]
    [InlineData(false, false, "25000000", (byte)3)]
    [InlineData(false, true, "24999999", (byte)4)]
    [InlineData(true, false, "18446744073709551615", (byte)3)]
    [InlineData(true, true, "9007199254740993", (byte)4)]
    public async Task OwnerAndServerWalletUseSameExactReadOnlyPath(bool versioned, bool inner, string amount, byte owner)
    {
        var request = ReceiptFixture.Request(amount, owner);
        var rpc = new ReceiptFixture.Rpc(ReceiptFixture.Transaction(request, versioned, inner));
        var observation = await ReceiptFixture.Verifier(rpc).VerifyAsync(request);
        Assert.Equal(ReceiptVerificationState.Verified, observation.State);
        Assert.Equal(amount, observation.VerifiedAmountAtomic);
        Assert.Equal(SolanaAddress.AssociatedTokenAccount(request.Destination), observation.Proof!.TokenAccount);
        Assert.Equal(new[] { "getGenesisHash", "getSignatureStatuses", "getTransaction" }, rpc.Methods);
    }

    [Fact]
    public async Task LegacyTransferUsesNetDeltaNotPostBalanceAndKnownZeroIsNotUnknown()
    {
        var request = ReceiptFixture.Request();
        var tx = ReceiptFixture.Transaction(request);
        var data = new byte[9]; data[0] = 3; BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(1), 25000000);
        var instruction = tx["transaction"]!["message"]!["instructions"]![0]!;
        instruction["accounts"] = new JsonArray(1, 2, 0); instruction["data"] = Encoders.Base58.EncodeData(data);
        tx["meta"]!["preTokenBalances"]![1]!["uiTokenAmount"]!["amount"] = "987654321";
        tx["meta"]!["postTokenBalances"]![1]!["uiTokenAmount"]!["amount"] = "1012654321";
        Assert.Equal(ReceiptVerificationState.Verified, (await ReceiptFixture.Verifier(new ReceiptFixture.Rpc(tx)).VerifyAsync(request)).State);
        tx["meta"]!["postTokenBalances"]![1]!["uiTokenAmount"]!["amount"] = "987654321";
        var zero = await ReceiptFixture.Verifier(new ReceiptFixture.Rpc(tx)).VerifyAsync(request);
        Assert.Equal(ReceiptVerificationState.Held, zero.State); Assert.Equal("0", zero.VerifiedAmountAtomic); Assert.Null(zero.Proof);
        tx["meta"]!["postTokenBalances"]![1]!["uiTokenAmount"]!["amount"] = "987654320";
        Assert.Equal("-1", (await ReceiptFixture.Verifier(new ReceiptFixture.Rpc(tx)).VerifyAsync(request)).VerifiedAmountAtomic);
    }

    public static IEnumerable<object[]> InvalidReceipts() => new[] { "signature", "secondarySignature", "version", "failed", "timeMissing",
        "old", "sameSecond", "future", "owner", "mint", "program", "decimals", "destination", "accountIndex", "duplicateBalance", "missingPost",
        "ataCreation", "zero", "short", "extra", "fractional", "noInner", "split", "outbound", "missingInstruction", "badTransfer", "loadedMissing", "loadedCount",
        "duplicateKeys", "missingVersion", "slot", "wrongTransferMint", "mixed", "token2022", "instructionAmount" }.Select(s => new object[] { s });

    [Theory]
    [MemberData(nameof(InvalidReceipts))]
    public async Task MissingContradictoryOrUnsupportedEvidenceNeverVerifies(string change)
    {
        var request = ReceiptFixture.Request();
        var tx = ReceiptFixture.Transaction(request, change.StartsWith("loaded", StringComparison.Ordinal), inner: false);
        var pre = tx["meta"]!["preTokenBalances"]!.AsArray();
        var post = tx["meta"]!["postTokenBalances"]!.AsArray();
        var instruction = tx["transaction"]!["message"]!["instructions"]![0]!;
        switch (change)
        {
            case "token2022": case "instructionAmount": case "unrelatedDelta": ReceiptFixture.MovementFault(tx, change); break;
            case "signature": tx["transaction"]!["signatures"]![0] = ReceiptFixture.Signature(8); break;
            case "secondarySignature": tx["transaction"]!["signatures"] = new JsonArray(ReceiptFixture.Signature(8), request.Signature); break;
            case "version": tx["version"] = 1; break;
            case "missingVersion": tx.Remove("version"); break;
            case "failed": tx["meta"]!["err"] = "InstructionError"; break;
            case "timeMissing": tx["blockTime"] = null; break;
            case "old": tx["blockTime"] = request.CreatedAt.AddDays(-1).ToUnixTimeSeconds(); break;
            case "sameSecond": tx["blockTime"] = request.CreatedAt.ToUnixTimeSeconds(); break;
            case "future": tx["blockTime"] = ReceiptFixture.Now.AddSeconds(1).ToUnixTimeSeconds(); break;
            case "owner": post[1]!["owner"] = ReceiptFixture.Address(8); break;
            case "mint": post[1]!["mint"] = ReceiptFixture.Address(8); break;
            case "program": post[1]!["programId"] = ReceiptFixture.Address(8); break;
            case "decimals": post[1]!["uiTokenAmount"]!["decimals"] = 9; break;
            case "destination": tx["transaction"]!["message"]!["accountKeys"]![2] = ReceiptFixture.Address(8); break;
            case "accountIndex": post[1]!["accountIndex"] = 200; break;
            case "duplicateBalance": pre.Add(pre[1]!.DeepClone()); break;
            case "missingPost": post.RemoveAt(1); break;
            case "ataCreation": pre.RemoveAt(1); break;
            case "zero": post[1]!["uiTokenAmount"]!["amount"] = "0"; break;
            case "short": post[1]!["uiTokenAmount"]!["amount"] = "24999999"; break;
            case "extra": post[1]!["uiTokenAmount"]!["amount"] = "25000001"; break;
            case "fractional": post[1]!["uiTokenAmount"]!["amount"] = "25.0"; break;
            case "noInner": tx["meta"]!["innerInstructions"] = null; break;
            case "split": tx["transaction"]!["message"]!["instructions"]!.AsArray().Add(instruction.DeepClone()); break;
            case "outbound": instruction["accounts"]![0] = 2; instruction["accounts"]![2] = 1; break;
            case "missingInstruction": tx["transaction"]!["message"]!["instructions"] = new JsonArray(); break;
            case "badTransfer": instruction["data"] = "1"; break;
            case "loadedMissing": tx["meta"]!["loadedAddresses"] = null; break;
            case "loadedCount": tx["meta"]!["loadedAddresses"]!["writable"] = new JsonArray(); break;
            case "duplicateKeys": tx["transaction"]!["message"]!["accountKeys"]![0] = tx["transaction"]!["message"]!["accountKeys"]![1]!.DeepClone(); break;
            case "slot": tx["slot"] = 123455; break;
            case "wrongTransferMint": instruction["accounts"]![1] = 0; break;
            case "sourceDelta": pre[0]!["uiTokenAmount"]!["amount"] = "25000001"; break;
            case "sourceOwner": post[0]!["owner"] = ReceiptFixture.Address(8); break;
            case "mixed": post.Add(post[1]!.DeepClone()); post[2]!["accountIndex"] = 0; break;
        }
        var result = await ReceiptFixture.Verifier(new ReceiptFixture.Rpc(tx)).VerifyAsync(request);
        Assert.Equal(ReceiptVerificationState.Held, result.State);
        Assert.Null(result.Proof);
    }

    [Theory]
    [InlineData("outage", ReceiptVerificationState.Pending, ReceiptReason.RpcUnavailable)]
    [InlineData("timeout", ReceiptVerificationState.Pending, ReceiptReason.RpcUnavailable)]
    [InlineData("streamOutage", ReceiptVerificationState.Pending, ReceiptReason.RpcUnavailable)]
    [InlineData("redirect", ReceiptVerificationState.Pending, ReceiptReason.RpcUnavailable)]
    [InlineData("oversize", ReceiptVerificationState.Pending, ReceiptReason.RpcUnavailable)]
    [InlineData("missing", ReceiptVerificationState.Pending, ReceiptReason.NotFinalized)]
    [InlineData("finality", ReceiptVerificationState.Pending, ReceiptReason.NotFinalized)]
    [InlineData("pruned", ReceiptVerificationState.Pending, ReceiptReason.NotFinalized)]
    [InlineData("network", ReceiptVerificationState.Held, ReceiptReason.WrongNetwork)]
    [InlineData("versionError", ReceiptVerificationState.Held, ReceiptReason.UnsupportedTransaction)]
    [InlineData("duplicateJson", ReceiptVerificationState.Held, ReceiptReason.UnsupportedTransaction)]
    public async Task UnavailableFinalityAndNetworkHaveSafeBoundedResults(string mutation, ReceiptVerificationState state, ReceiptReason reason)
    {
        var request = ReceiptFixture.Request(); var rpc = new ReceiptFixture.Rpc(ReceiptFixture.Transaction(request), mutation);
        var result = await ReceiptFixture.Verifier(rpc).VerifyAsync(request);
        Assert.Equal(state, result.State); Assert.Equal(reason, result.Reason); Assert.Null(result.Proof);
        Assert.InRange(rpc.Calls, 1, 3);
        Assert.DoesNotContain("sensitive", JsonSerializer.Serialize(result));
        Assert.DoesNotContain("never-log", JsonSerializer.Serialize(result));
    }

    [Theory]
    [InlineData(null, ReceiptReason.ConfigurationMissing)]
    [InlineData("", ReceiptReason.ConfigurationMissing)]
    [InlineData("http://rpc.example.test", ReceiptReason.ConfigurationInvalid)]
    [InlineData("https://127.0.0.1", ReceiptReason.ConfigurationInvalid)]
    [InlineData("https://rpc.example.test:444", ReceiptReason.ConfigurationInvalid)]
    [InlineData("https://user:secret@rpc.example.test", ReceiptReason.ConfigurationInvalid)]
    [InlineData("https://rpc.example.test/#fragment", ReceiptReason.ConfigurationInvalid)]
    [InlineData("garbage", ReceiptReason.ConfigurationInvalid)]
    public async Task UnsetAndInvalidHostConfigurationNeverSends(string? url, ReceiptReason reason)
    {
        var request = ReceiptFixture.Request(); var rpc = new ReceiptFixture.Rpc(ReceiptFixture.Transaction(request));
        var verifier = ReceiptFixture.Verifier(rpc, url);
        Assert.Equal(reason, verifier.ConfigurationError);
        Assert.Equal(reason, (await verifier.VerifyAsync(request)).Reason);
        Assert.Equal(0, rpc.Calls);
    }

    [Fact]
    public async Task MalformedImmutableFeeSnapshotRemainsHeldBeforeRpc()
    {
        var request = ReceiptFixture.Request() with { MerchantFeeConfigured = true, MerchantFeeBasisPoints = -1 };
        var tx = ReceiptFixture.Transaction(request); var rpc = new ReceiptFixture.Rpc(tx);
        var result = await ReceiptFixture.Verifier(rpc).VerifyAsync(request);
        Assert.Equal(ReceiptReason.MerchantFeeAttributionUnsupported, result.Reason);
        Assert.Equal(ReceiptVerificationState.Held, result.State); Assert.Null(result.VerifiedAmountAtomic); Assert.Equal(0, rpc.Calls);
        Assert.Equal(ReceiptReason.MerchantFeeAttributionUnsupported,
            SolanaReceiptVerifier.ValidateTransaction(JsonSerializer.SerializeToElement(tx), request, ReceiptFixture.Now).Reason);
    }

    [Theory]
    [InlineData("txHash")]
    [InlineData("0OIl")]
    [InlineData("11111111111111111111111111111111")]
    [InlineData("")]
    public async Task SignatureMustBeCanonicalSixtyFourBytes(string signature)
    {
        var request = ReceiptFixture.Request() with { Signature = signature };
        var rpc = new ReceiptFixture.Rpc(new JsonObject());
        Assert.Equal(ReceiptReason.InvalidSignature, (await ReceiptFixture.Verifier(rpc).VerifyAsync(request)).Reason);
        Assert.Equal(0, rpc.Calls);
    }
}
