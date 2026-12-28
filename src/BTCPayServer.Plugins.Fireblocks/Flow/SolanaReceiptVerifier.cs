using System.Buffers.Binary;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using Microsoft.Extensions.Configuration;
using NBitcoin.DataEncoders;

namespace BTCPayServer.Plugins.Fireblocks.Flow;

public sealed class SolanaReceiptVerifier : ISolanaReceiptVerifier
{
    public const string HttpClientName = "Fireblocks.SolanaReceipt";
    private const int MaxResponseBytes = 512 * 1024;
    private readonly HttpClient _http;
    private readonly Uri? _endpoint;
    private readonly TimeProvider _clock;
    public ReceiptReason? ConfigurationError { get; }

    public SolanaReceiptVerifier(HttpClient http, IConfiguration configuration, TimeProvider clock)
    {
        _http = http;
        _clock = clock;
        var configured = configuration["FIREBLOCKS_SOLANA_RECEIPT_RPC_URL"];
        if (string.IsNullOrEmpty(configured)) ConfigurationError = ReceiptReason.ConfigurationMissing;
        else if (configured.Length > 2048 || !Uri.TryCreate(configured, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.IsLoopback || uri.HostNameType != UriHostNameType.Dns ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            ConfigurationError = ReceiptReason.ConfigurationInvalid;
        else _endpoint = uri;
    }

    public async Task<SolanaReceiptObservation> VerifyAsync(SolanaReceiptRequest request, CancellationToken cancellationToken = default)
    {
        if (request.MerchantFeeConfigured) return Held(ReceiptReason.MerchantFeeAttributionUnsupported);
        if (ConfigurationError is { } configError) return Pending(configError);
        if (!SolanaAddress.IsCanonical(request.Signature, 64)) return Held(ReceiptReason.InvalidSignature);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var genesis = await CallAsync("getGenesisHash", Array.Empty<object>(), timeout.Token);
            if (genesis.GetString() != SolanaReceiptProof.Mainnet) return Held(ReceiptReason.WrongNetwork);
            var statuses = await CallAsync("getSignatureStatuses", new object[] { new[] { request.Signature }, new { searchTransactionHistory = true } }, timeout.Token);
            var values = statuses.GetProperty("value");
            if (values.GetArrayLength() != 1) return Held(ReceiptReason.IncompleteMetadata);
            var status = values[0];
            if (status.ValueKind == JsonValueKind.Null || Text(status, "confirmationStatus") != "finalized")
                return Pending(ReceiptReason.NotFinalized);
            if (status.GetProperty("err").ValueKind != JsonValueKind.Null) return Held(ReceiptReason.FailedTransaction);
            var transaction = await CallAsync("getTransaction", new object[] { request.Signature,
                new { commitment = "finalized", encoding = "json", maxSupportedTransactionVersion = 0 } }, timeout.Token);
            if (transaction.ValueKind == JsonValueKind.Null) return Pending(ReceiptReason.NotFinalized);
            if (transaction.GetProperty("slot").GetInt64() != status.GetProperty("slot").GetInt64())
                return Held(ReceiptReason.IncompleteMetadata);
            return ValidateTransaction(transaction, request, _clock.GetUtcNow());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return Pending(ReceiptReason.RpcUnavailable); }
        catch (HttpRequestException) { return Pending(ReceiptReason.RpcUnavailable); }
        catch (IOException) { return Pending(ReceiptReason.RpcUnavailable); }
        catch (RpcUnavailableException) { return Pending(ReceiptReason.RpcUnavailable); }
        catch (RpcUnsupportedException) { return Held(ReceiptReason.UnsupportedTransaction); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentException)
        { return Held(ReceiptReason.UnsupportedTransaction); }
    }

    private async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        { Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = parameters }) };
        using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new RpcUnavailableException(); // includes every redirect
        if (response.Content.Headers.ContentLength > MaxResponseBytes) throw new RpcUnavailableException();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(chunk, ct)) != 0)
        {
            if (buffer.Length + count > MaxResponseBytes) throw new RpcUnavailableException();
            buffer.Write(chunk, 0, count);
        }
        using var json = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
        RejectDuplicateProperties(json.RootElement);
        var root = json.RootElement;
        if (Text(root, "jsonrpc") != "2.0" || root.GetProperty("id").GetInt32() != 1)
            throw new RpcUnavailableException();
        if (root.TryGetProperty("error", out var error))
        {
            if (error.TryGetProperty("code", out var code) && code.TryGetInt32(out var number) && number == -32015)
                throw new RpcUnsupportedException();
            throw new RpcUnavailableException();
        }
        return root.GetProperty("result").Clone();
    }

    // Pure, deterministic validator. Only RPC-fetched, cluster-pinned data enters here in production.
    public static SolanaReceiptObservation ValidateTransaction(JsonElement tx, SolanaReceiptRequest request, DateTimeOffset now)
    {
        try { return Validate(tx, request, now); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentException or IndexOutOfRangeException)
        { return Held(ReceiptReason.IncompleteMetadata); }
    }

    private static SolanaReceiptObservation Validate(JsonElement tx, SolanaReceiptRequest request, DateTimeOffset now)
    {
        RejectDuplicateProperties(tx);
        if (request.MerchantFeeConfigured) return Held(ReceiptReason.MerchantFeeAttributionUnsupported);
        if (!SolanaAddress.IsCanonical(request.Signature, 64)) return Held(ReceiptReason.InvalidSignature);
        if (!SolanaAddress.IsCanonical(request.Destination, 32)) return Held(ReceiptReason.UnsupportedDestination);
        if (!Atomic(request.AmountAtomic, out var claimed) || claimed == 0) return Held(ReceiptReason.AmountMismatch);
        var version = tx.GetProperty("version");
        var versioned = version.ValueKind == JsonValueKind.Number && version.GetInt32() == 0;
        if (!versioned && !(version.ValueKind == JsonValueKind.String && version.GetString() == "legacy"))
            return Held(ReceiptReason.UnsupportedTransaction);
        var transaction = tx.GetProperty("transaction");
        var signatures = transaction.GetProperty("signatures").EnumerateArray().Select(s => s.GetString()).ToArray();
        if (signatures.Length == 0 || signatures[0] != request.Signature || signatures.Any(s => !SolanaAddress.IsCanonical(s, 64)))
            return Held(ReceiptReason.InvalidSignature);
        var meta = tx.GetProperty("meta");
        if (meta.GetProperty("err").ValueKind != JsonValueKind.Null) return Held(ReceiptReason.FailedTransaction);
        var slot = tx.GetProperty("slot").GetInt64();
        if (slot <= 0) return Held(ReceiptReason.IncompleteMetadata);
        if (tx.GetProperty("blockTime").ValueKind != JsonValueKind.Number) return Held(ReceiptReason.UncertainTime);
        var blockTime = DateTimeOffset.FromUnixTimeSeconds(tx.GetProperty("blockTime").GetInt64());
        // No webhook-time freshness. Whole-second chain time must be strictly after
        // the immutable creation instant, with a conservative 2s clock uncertainty margin.
        if (blockTime <= request.CreatedAt.AddSeconds(2)) return Held(ReceiptReason.StaleTransaction);
        if (blockTime > now) return Held(ReceiptReason.UncertainTime);
        var message = transaction.GetProperty("message");
        var keys = message.GetProperty("accountKeys").EnumerateArray().Select(k => k.GetString()!).ToList();
        if (versioned)
        {
            var loaded = meta.GetProperty("loadedAddresses");
            var writable = loaded.GetProperty("writable").EnumerateArray().Select(k => k.GetString()!).ToArray();
            var readOnly = loaded.GetProperty("readonly").EnumerateArray().Select(k => k.GetString()!).ToArray();
            var lookups = message.GetProperty("addressTableLookups").EnumerateArray().ToArray();
            if (lookups.Sum(l => l.GetProperty("writableIndexes").GetArrayLength()) != writable.Length ||
                lookups.Sum(l => l.GetProperty("readonlyIndexes").GetArrayLength()) != readOnly.Length)
                return Held(ReceiptReason.IncompleteMetadata);
            keys.AddRange(writable); keys.AddRange(readOnly);
        }
        if (keys.Count is 0 or > 256 || keys.Distinct(StringComparer.Ordinal).Count() != keys.Count ||
            keys.Any(k => !SolanaAddress.IsCanonical(k, 32))) return Held(ReceiptReason.IncompleteMetadata);
        var ata = SolanaAddress.AssociatedTokenAccount(request.Destination);
        var index = keys.IndexOf(ata);
        if (index < 0) return Held(ReceiptReason.UnsupportedDestination);
        var pre = Balances(meta.GetProperty("preTokenBalances"), keys.Count);
        var post = Balances(meta.GetProperty("postTokenBalances"), keys.Count);
        if (!post.TryGetValue(index, out var received)) return Held(ReceiptReason.WrongAssetOrOwner);
        if (!pre.TryGetValue(index, out var before)) return Held(ReceiptReason.AtaCreationUnsupported);
        if (!ValidRecipient(received, request.Destination) || !ValidRecipient(before, request.Destination))
            return Held(ReceiptReason.WrongAssetOrOwner);
        var delta = (System.Numerics.BigInteger)received.Amount - before.Amount;
        var verified = delta.ToString(CultureInfo.InvariantCulture);
        if (delta <= 0 || delta != claimed) return Held(ReceiptReason.AmountMismatch, verified);
        var outer = message.GetProperty("instructions").EnumerateArray().ToArray();
        var instructions = outer.ToList();
        var inner = meta.GetProperty("innerInstructions");
        var seen = new HashSet<int>();
        foreach (var group in inner.EnumerateArray())
        {
            var parent = group.GetProperty("index").GetInt32();
            if (parent < 0 || parent >= outer.Length || !seen.Add(parent)) return Held(ReceiptReason.IncompleteMetadata);
            instructions.AddRange(group.GetProperty("instructions").EnumerateArray());
        }
        var transfers = new List<(int Source, int Destination, ulong Amount)>();
        foreach (var instruction in instructions)
        {
            var programIndex = instruction.GetProperty("programIdIndex").GetInt32();
            if (programIndex < 0 || programIndex >= keys.Count) return Held(ReceiptReason.IncompleteMetadata);
            var accounts = instruction.GetProperty("accounts").EnumerateArray().Select(a => a.GetInt32()).ToArray();
            if (accounts.Any(a => a < 0 || a >= keys.Count)) return Held(ReceiptReason.IncompleteMetadata);
            var program = keys[programIndex];
            if (program == "TokenzQdBNbLqP5VEhdkAS6EPFLC1PHnBqCXEpPxuEb") return Held(ReceiptReason.WrongAssetOrOwner);
            if (program != SolanaAddress.TokenProgram) continue;
            var data = Encoders.Base58.DecodeData(instruction.GetProperty("data").GetString()!);
            if (data.Length == 9 && data[0] == 3 && accounts.Length == 3)
                transfers.Add((accounts[0], accounts[1], BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(1))));
            else if (data.Length == 10 && data[0] == 12 && data[9] == 6 && accounts.Length == 4 && keys[accounts[1]] == FireblocksStoreConfig.UsdcMint)
                transfers.Add((accounts[0], accounts[2], BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(1))));
            else return Held(ReceiptReason.AmbiguousMovements, verified);
        }
        if (transfers.Count != 1 || transfers[0].Destination != index || transfers[0].Source == index || transfers[0].Amount != claimed)
            return Held(ReceiptReason.AmbiguousMovements, verified);
        var source = transfers[0].Source;
        if (!pre.TryGetValue(source, out var sourcePre) || !post.TryGetValue(source, out var sourcePost) ||
            !ValidRecipient(sourcePre, sourcePost.Owner) || !ValidRecipient(sourcePost, sourcePre.Owner) ||
            (System.Numerics.BigInteger)sourcePre.Amount - sourcePost.Amount != claimed ||
            !pre.Keys.Order().SequenceEqual(post.Keys.Order()) || pre.Any(b => b.Key != source && b.Key != index && b.Value != post[b.Key]))
            return Held(ReceiptReason.AmbiguousMovements, verified);
        return new(ReceiptVerificationState.Verified, ReceiptReason.FinalizedReceipt, verified,
            new SolanaReceiptProof(request, SolanaReceiptProof.Mainnet, ata, verified!, slot, blockTime));
    }

    private sealed record Balance(string Mint, string Owner, string Program, int Decimals, ulong Amount);
    private static Dictionary<int, Balance> Balances(JsonElement values, int count)
    {
        var result = new Dictionary<int, Balance>();
        foreach (var balance in values.EnumerateArray())
        {
            var index = balance.GetProperty("accountIndex").GetInt32();
            if (index < 0 || index >= count) throw new FormatException();
            var units = balance.GetProperty("uiTokenAmount");
            if (!Atomic(Text(units, "amount"), out var amount)) throw new FormatException();
            result.Add(index, new Balance(Text(balance, "mint")!, Text(balance, "owner")!, Text(balance, "programId")!,
                units.GetProperty("decimals").GetInt32(), amount));
        }
        return result;
    }
    private static bool ValidRecipient(Balance b, string owner) => b.Mint == FireblocksStoreConfig.UsdcMint &&
        b.Owner == owner && SolanaAddress.IsCanonical(owner, 32) && b.Program == SolanaAddress.TokenProgram && b.Decimals == 6;
    private static bool Atomic(string? value, out ulong amount)
    {
        amount = 0;
        return value is { Length: > 0 and <= 20 } && (value.Length == 1 || value[0] != '0') &&
            ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out amount);
    }
    private static string? Text(JsonElement element, string property) => element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            { if (!names.Add(property.Name)) throw new FormatException(); RejectDuplicateProperties(property.Value); }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) RejectDuplicateProperties(item);
    }
    private static SolanaReceiptObservation Pending(ReceiptReason reason) => new(ReceiptVerificationState.Pending, reason);
    private static SolanaReceiptObservation Held(ReceiptReason reason, string? amount = null) => new(ReceiptVerificationState.Held, reason, amount);
    private sealed class RpcUnavailableException : Exception;
    private sealed class RpcUnsupportedException : Exception;
}
