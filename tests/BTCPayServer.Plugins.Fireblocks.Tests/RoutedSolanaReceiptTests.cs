using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Data;
using BTCPayServer.Plugins.Fireblocks.Flow;
using NBitcoin.DataEncoders;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

internal static class RoutedReceiptFixture
{
    public static JsonObject V1(SolanaReceiptRequest request)
    {
        var tx = ReceiptFixture.Transaction(request);
        tx["version"] = 1;
        var message = tx["transaction"]!["message"]!;
        message.AsObject().Remove("addressTableLookups");
        message["header"] = JsonSerializer.SerializeToNode(new { numRequiredSignatures = 1, numReadonlySignedAccounts = 0, numReadonlyUnsignedAccounts = 3 });
        message["recentBlockhash"] = ReceiptFixture.Address(12);
        message["transactionConfig"] = JsonSerializer.SerializeToNode(new { priorityFee = (ulong?)1200, computeUnitLimit = (uint?)200000,
            loadedAccountsDataSizeLimit = (uint?)65536, heapSize = (uint?)null });
        return tx;
    }

    public static JsonObject RoutedV0(SolanaReceiptRequest request)
    {
        var tx = ReceiptFixture.Transaction(request, versioned: true, inner: true);
        var loaded = tx["meta"]!["loadedAddresses"]!;
        foreach (var value in new byte[] { 10, 11, 12 }) loaded["writable"]!.AsArray().Add(ReceiptFixture.Address(value));
        loaded["readonly"]!.AsArray().Add("11111111111111111111111111111111");
        var lookup = tx["transaction"]!["message"]!["addressTableLookups"]![0]!;
        lookup["writableIndexes"] = new JsonArray(0, 1, 2, 3); lookup["readonlyIndexes"] = new JsonArray(4);
        var transfers = tx["meta"]!["innerInstructions"]![0]!["instructions"]!.AsArray();
        var principal = transfers[0]!.DeepClone(); transfers.Clear();
        var creation = new byte[52]; BinaryPrimitives.WriteUInt64LittleEndian(creation.AsSpan(4), 2039280);
        BinaryPrimitives.WriteUInt64LittleEndian(creation.AsSpan(12), 165);
        Encoders.Base58.DecodeData(SolanaAddress.TokenProgram).CopyTo(creation, 20);
        transfers.Add(Instruction(9, new[] { 0, 8 }, creation));
        var initialize = new byte[33]; initialize[0] = 18;
        Encoders.Base58.DecodeData(ReceiptFixture.Address(14)).CopyTo(initialize, 1);
        transfers.Add(Instruction(3, new[] { 8, 2 }, initialize));
        transfers.Add(Transfer(3, 6, 2, 7, 0, 500000));
        transfers.Add(Transfer(3, 6, 2, 1, 0, ulong.Parse(request.AmountAtomic, CultureInfo.InvariantCulture)));
        transfers.Add(principal);
        transfers.Add(Instruction(3, new[] { 8, 0, 0 }, new byte[] { 9 }));
        tx["meta"]!["preTokenBalances"]![0]!["uiTokenAmount"]!["amount"] = "0";
        foreach (var name in new[] { "preTokenBalances", "postTokenBalances" })
        {
            var balances = tx["meta"]![name]!.AsArray();
            foreach (var index in new[] { 6, 7 })
            {
                var extra = balances[0]!.DeepClone(); extra["accountIndex"] = index; extra["owner"] = ReceiptFixture.Address((byte)(index + 7));
                extra["uiTokenAmount"]!["amount"] = (name == "preTokenBalances" && index == 6
                    ? ulong.Parse(request.AmountAtomic, CultureInfo.InvariantCulture) + 500000 : name == "postTokenBalances" && index == 7 ? 500000UL : 0UL).ToString(CultureInfo.InvariantCulture);
                balances.Add(extra);
            }
        }
        return tx;
    }

    public static void AddFee(JsonObject tx, ulong fee)
    {
        var inner = tx["meta"]!["innerInstructions"]!.AsArray();
        var instructions = inner.Count > 0 ? inner[0]!["instructions"]!.AsArray() : tx["transaction"]!["message"]!["instructions"]!.AsArray();
        var transfer = instructions.Last()!.DeepClone();
        var destination = transfer["accounts"]![2]!.GetValue<int>();
        var source = transfer["accounts"]![0]!.GetValue<int>();
        var bytes = Encoders.Base58.DecodeData(transfer["data"]!.GetValue<string>());
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(1), fee); transfer["data"] = Encoders.Base58.EncodeData(bytes); instructions.Add(transfer);
        foreach (var (name, index) in new[] { ("preTokenBalances", source), ("postTokenBalances", destination) })
        {
            var balance = tx["meta"]![name]!.AsArray().Single(b => b!["accountIndex"]!.GetValue<int>() == index)!;
            balance["uiTokenAmount"]!["amount"] = (ulong.Parse(balance["uiTokenAmount"]!["amount"]!.GetValue<string>(), CultureInfo.InvariantCulture) + fee).ToString(CultureInfo.InvariantCulture);
        }
    }

    public static JsonNode Transfer(int program, int source, int mint, int destination, int authority, ulong amount)
    {
        var data = new byte[10]; data[0] = 12; data[9] = 6; BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(1), amount);
        return Instruction(program, new[] { source, mint, destination, authority }, data);
    }
    public static JsonNode Instruction(int program, int[] accounts, byte[] data) => JsonSerializer.SerializeToNode(new { programIdIndex = program, accounts, data = Encoders.Base58.EncodeData(data) })!;
    public static SolanaReceiptObservation Validate(JsonNode tx, SolanaReceiptRequest request) =>
        SolanaReceiptVerifier.ValidateTransaction(JsonSerializer.SerializeToElement(tx), request, ReceiptFixture.Now);
}

public sealed class RoutedSolanaReceiptTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task V1UsesStaticKeysAndRequestsVersionOne(bool omitLoadedAddresses)
    {
        var request = ReceiptFixture.Request(); var tx = RoutedReceiptFixture.V1(request);
        if (omitLoadedAddresses) tx["meta"]!.AsObject().Remove("loadedAddresses");
        var rpc = new ReceiptFixture.Rpc(tx);
        var result = await ReceiptFixture.Verifier(rpc).VerifyAsync(request);
        Assert.Equal(ReceiptVerificationState.Verified, result.State); Assert.Equal(request.AmountAtomic, result.Proof!.AmountAtomic);
        Assert.Equal(3, rpc.Calls);
    }

    [Theory]
    [InlineData("configMissing")][InlineData("configFieldMissing")][InlineData("configUnknown")][InlineData("configWrongType")]
    [InlineData("negativeLimit")][InlineData("fractionalLimit")][InlineData("limitOverflow")][InlineData("feeOverflow")]
    [InlineData("heapSmall")][InlineData("heapUnaligned")][InlineData("headerMissing")][InlineData("signatureCount")]
    [InlineData("readonlySigned")][InlineData("readonlyUnsigned")][InlineData("readonlyRecipient")][InlineData("blockhash")]
    [InlineData("lookups")][InlineData("loadedWritable")][InlineData("loadedReadonly")][InlineData("badIndex")][InlineData("unknownVersion")]
    public void IncompleteOrConflictingV1StructureIsHeld(string fault)
    {
        var request = ReceiptFixture.Request(); var tx = RoutedReceiptFixture.V1(request);
        var message = tx["transaction"]!["message"]!;
        var config = message["transactionConfig"]!;
        switch (fault)
        {
            case "configMissing": message.AsObject().Remove("transactionConfig"); break;
            case "configFieldMissing": config.AsObject().Remove("computeUnitLimit"); break;
            case "configUnknown": config["unknownFlag"] = 1; break;
            case "configWrongType": config["priorityFee"] = "1200"; break;
            case "negativeLimit": config["computeUnitLimit"] = -1; break;
            case "fractionalLimit": config["computeUnitLimit"] = 2.5; break;
            case "limitOverflow": config["computeUnitLimit"] = 4294967296UL; break;
            case "feeOverflow": config["priorityFee"] = JsonNode.Parse("18446744073709551616"); break;
            case "heapSmall": config["heapSize"] = 16384; break;
            case "heapUnaligned": config["heapSize"] = 32769; break;
            case "headerMissing": message.AsObject().Remove("header"); break;
            case "signatureCount": message["header"]!["numRequiredSignatures"] = 2; break;
            case "readonlySigned": message["header"]!["numReadonlySignedAccounts"] = 1; break;
            case "readonlyUnsigned": message["header"]!["numReadonlyUnsignedAccounts"] = 8; break;
            case "readonlyRecipient": message["header"]!["numReadonlyUnsignedAccounts"] = 4; break;
            case "blockhash": message["recentBlockhash"] = "not-a-blockhash"; break;
            case "lookups": message["addressTableLookups"] = new JsonArray(new JsonObject()); break;
            case "loadedWritable": tx["meta"]!["loadedAddresses"]!["writable"] = new JsonArray(ReceiptFixture.Address(8)); break;
            case "loadedReadonly": tx["meta"]!["loadedAddresses"]!["readonly"] = new JsonArray(ReceiptFixture.Address(8)); break;
            case "badIndex": message["instructions"]![0]!["accounts"]![2] = 200; break;
            case "unknownVersion": tx["version"] = 2; break;
        }
        var result = RoutedReceiptFixture.Validate(tx, request);
        Assert.Equal(ReceiptVerificationState.Held, result.State); Assert.Null(result.Proof);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecipientDeltaAllowsRoutedLoadedV0ButNotAnotherWallet(bool wrongRecipient)
    {
        var request = ReceiptFixture.Request(); var tx = RoutedReceiptFixture.RoutedV0(request);
        if (wrongRecipient)
        {
            tx["meta"]!["loadedAddresses"]!["writable"]![0] = SolanaAddress.AssociatedTokenAccount(ReceiptFixture.Address(8));
            foreach (var name in new[] { "preTokenBalances", "postTokenBalances" }) tx["meta"]![name]![1]!["owner"] = ReceiptFixture.Address(8);
        }
        var result = RoutedReceiptFixture.Validate(tx, request);
        Assert.Equal(wrongRecipient ? ReceiptVerificationState.Held : ReceiptVerificationState.Verified, result.State);
        if (wrongRecipient) Assert.Null(result.Proof);
        else Assert.Equal("25000000", result.Proof!.Gross);
    }

    [Theory]
    [InlineData("debit")][InlineData("authority")][InlineData("approve")][InlineData("close")][InlineData("newAta")]
    public void MerchantMutationsAndNewAtasRemainHeld(string fault)
    {
        var request = ReceiptFixture.Request(); var tx = RoutedReceiptFixture.RoutedV0(request);
        if (fault == "newAta") tx["meta"]!["preTokenBalances"]!.AsArray().RemoveAt(1);
        else tx["meta"]!["innerInstructions"]![0]!["instructions"]!.AsArray().Add(fault == "debit"
            ? RoutedReceiptFixture.Transfer(3, 5, 2, 1, 0, 1)
            : RoutedReceiptFixture.Instruction(3, new[] { 5, 0, 0 }, new byte[] { fault == "authority" ? (byte)6 : fault == "approve" ? (byte)4 : (byte)9 }));
        var result = RoutedReceiptFixture.Validate(tx, request);
        Assert.Equal(ReceiptVerificationState.Held, result.State); Assert.Null(result.Proof);
        if (fault == "newAta") Assert.Equal(ReceiptReason.AtaCreationUnsupported, result.Reason);
    }

    [Theory]
    [InlineData(false, "109999999", false)][InlineData(false, "110000000", true)][InlineData(false, "110000001", true)]
    [InlineData(true, "110099999", false)][InlineData(true, "110100000", true)][InlineData(true, "110100001", true)]
    public void OverpaymentUsesAdditiveImmutableFeeBoundaryAndActualGross(bool fee, string received, bool review)
    {
        var request = ReceiptFixture.Request(received) with { InvoiceAmountAtomic = "100000000", MerchantFeeConfigured = fee, MerchantFeeBasisPoints = fee ? 10 : 0 };
        var result = RoutedReceiptFixture.Validate(ReceiptFixture.Transaction(request), request);
        Assert.Equal(review ? ReceiptVerificationState.Held : ReceiptVerificationState.Verified, result.State);
        Assert.Equal(review ? ReceiptReason.OverpaymentReview : ReceiptReason.FinalizedReceipt, result.Reason);
        Assert.Equal(received, result.VerifiedAmountAtomic);
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public void ExactFeeInclusiveAndSeparateFeeCreditCountActualGrossOnce(bool separate)
    {
        var request = ReceiptFixture.Request(separate ? "100000000" : "100100000") with
        { InvoiceAmountAtomic = "100000000", MerchantFeeConfigured = true, MerchantFeeBasisPoints = 10 };
        var tx = ReceiptFixture.Transaction(request, versioned: true, inner: true);
        if (separate) RoutedReceiptFixture.AddFee(tx, 100000);
        var result = RoutedReceiptFixture.Validate(tx, request);
        Assert.Equal(ReceiptVerificationState.Verified, result.State); Assert.Equal("100100000", result.Proof!.Gross);
        Assert.Equal(separate ? "100000" : "0", result.Proof.AdditionalFee);
        Assert.Equal(request.AmountAtomic, result.Proof.AmountAtomic);
    }

    [Theory]
    [InlineData("109999999", false)][InlineData("110000000", true)][InlineData("110000001", true)]
    public void SeparateFeeIsCountedOnceAtTheGrossReviewBoundary(string principal, bool review)
    {
        var request = ReceiptFixture.Request(principal) with { InvoiceAmountAtomic = "100000000", MerchantFeeConfigured = true, MerchantFeeBasisPoints = 10 };
        var tx = ReceiptFixture.Transaction(request, versioned: true, inner: true); RoutedReceiptFixture.AddFee(tx, 100000);
        var result = RoutedReceiptFixture.Validate(tx, request);
        Assert.Equal(review ? ReceiptReason.OverpaymentReview : ReceiptReason.FinalizedReceipt, result.Reason);
        Assert.Equal((ulong.Parse(principal, CultureInfo.InvariantCulture) + 100000).ToString(CultureInfo.InvariantCulture), result.VerifiedAmountAtomic);
    }

    [Theory]
    [InlineData(1, "110010000")][InlineData(20, "110200000")]
    public void ReviewBufferIsNotHardcodedOrCompounded(int bps, string boundary)
    {
        var request = ReceiptFixture.Request(boundary) with { InvoiceAmountAtomic = "100000000", MerchantFeeConfigured = true, MerchantFeeBasisPoints = bps };
        Assert.Equal(ReceiptReason.OverpaymentReview, RoutedReceiptFixture.Validate(ReceiptFixture.Transaction(request), request).Reason);
        request = request with { AmountAtomic = (ulong.Parse(boundary, CultureInfo.InvariantCulture) - 1).ToString(CultureInfo.InvariantCulture) };
        Assert.Equal(ReceiptVerificationState.Verified, RoutedReceiptFixture.Validate(ReceiptFixture.Transaction(request), request).State);
    }

    [Theory]
    [InlineData("0", 0)][InlineData("0.0001", 1)][InlineData("0.001", 10)][InlineData("0.002", 20)]
    [InlineData("-0.0001", -1)][InlineData("0.0021", -1)][InlineData("0.00001", -1)]
    public void FeeSnapshotIsValidatedAndRemainsBoundEvenForZeroRate(string percentage, int expectedBps)
    {
        var config = TestData.Config(); config.SolanaDestinationAddress = ReceiptFixture.Address(3); config.MerchantFeeEnabled = true;
        var creation = JsonSerializer.SerializeToNode(FlowPaymentRequestFactory.Create(config, "invoice", "attempt", 100m, 900))!;
        creation["feeConfig"]!["recipients"]![0]!["percentage"] = decimal.Parse(percentage, CultureInfo.InvariantCulture);
        var attempt = new FlowPaymentAttempt { Id = "attempt", StoreId = "store", InvoiceId = "invoice", FlowId = "flow", AttemptNumber = 1, State = FlowAttemptState.Created,
            RequestedUsd = 100m, CreatedAt = ReceiptFixture.Now.AddMinutes(-5), ExpiresAt = ReceiptFixture.Now.AddMinutes(10),
            ApiEndpoint = config.ApiEndpoint, EnvironmentId = config.EnvironmentId, CreationRequest = creation.ToJsonString() };
        var evidence = new FlowSettlementEvidence(ReceiptFixture.Signature(), "100", "100000000", 100m, ReceiptFixture.Now,
            config.SolanaDestinationAddress, ReceiptFixture.Now);
        var request = SolanaReceiptRequest.Create(attempt, evidence);
        Assert.Equal(expectedBps, request.MerchantFeeBasisPoints);
        var observation = RoutedReceiptFixture.Validate(ReceiptFixture.Transaction(request), request);
        Assert.Equal(expectedBps >= 0 ? ReceiptVerificationState.Verified : ReceiptVerificationState.Held, observation.State);
        if (observation.Proof is { } proof)
        {
            Assert.True(proof.Matches(attempt, evidence));
            creation["feeConfig"]!["recipients"]![0]!["percentage"] = .0015m;
            attempt.CreationRequest = creation.ToJsonString();
            Assert.False(proof.Matches(attempt, evidence));
        }
        creation["feeConfig"]!["recipients"]![0]!["Percentage"] = .001m;
        attempt.CreationRequest = creation.ToJsonString();
        Assert.False(SolanaReceiptRequest.Create(attempt, evidence).ValidFee);
    }

    [Theory]
    [InlineData("short")][InlineData("shortWithFee")][InlineData("unexplained")][InlineData("embeddedExtra")][InlineData("wrongSource")][InlineData("wrongParent")][InlineData("feeDisabled")]
    public void FeeBufferNeverFillsShortfallOrAuthorizesUnexplainedMovements(string fault)
    {
        var request = ReceiptFixture.Request("100000000") with { InvoiceAmountAtomic = "100000000", MerchantFeeConfigured = true, MerchantFeeBasisPoints = 10 };
        var tx = ReceiptFixture.Transaction(request, versioned: true, inner: true);
        if (fault == "short") tx["meta"]!["postTokenBalances"]![1]!["uiTokenAmount"]!["amount"] = "99999999";
        else
        {
            RoutedReceiptFixture.AddFee(tx, fault == "unexplained" ? 100001UL : 100000UL);
            if (fault == "shortWithFee")
            {
                tx["meta"]!["postTokenBalances"]![1]!["uiTokenAmount"]!["amount"] = "100099999";
                tx["meta"]!["innerInstructions"]![0]!["instructions"]![0]!["data"] = RoutedReceiptFixture.Transfer(3, 1, 2, 5, 0, 99999999)["data"]!.DeepClone();
            }
            var instructions = tx["meta"]!["innerInstructions"]![0]!["instructions"]!.AsArray();
            if (fault == "embeddedExtra") { instructions.RemoveAt(1); instructions[0]!["data"] = RoutedReceiptFixture.Transfer(3, 1, 2, 5, 0, 100100000)["data"]!.DeepClone(); }
            if (fault == "wrongSource") instructions[1]!["accounts"]![0] = 0;
            if (fault == "wrongParent")
            {
                tx["transaction"]!["message"]!["instructions"]!.AsArray().Add(tx["transaction"]!["message"]!["instructions"]![0]!.DeepClone());
                var extra = instructions[1]!.DeepClone(); instructions.RemoveAt(1);
                tx["meta"]!["innerInstructions"]!.AsArray().Add(new JsonObject { ["index"] = 1, ["instructions"] = new JsonArray(extra) });
            }
            if (fault == "feeDisabled") request = request with { MerchantFeeConfigured = false, MerchantFeeBasisPoints = 0 };
        }
        var result = RoutedReceiptFixture.Validate(tx, request);
        Assert.Equal(ReceiptVerificationState.Held, result.State); Assert.Null(result.Proof);
    }
}
