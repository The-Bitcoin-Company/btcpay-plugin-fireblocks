using Microsoft.Extensions.Logging;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace BTCPayServer.Plugins.Fireblocks.Wallets;

public interface IDynamicWalletSdk
{
    bool IsInstalled { get; }
    Task<WalletRecoveryData> CreateAsync(string environment, string token, CancellationToken cancellationToken);
    Task VerifyAsync(WalletRecoveryData wallet, string environment, string token, CancellationToken cancellationToken);
}

public sealed class DynamicWalletSdk(ILogger<DynamicWalletSdk> logger) : IDynamicWalletSdk
{
    private const string SignerPath = "/opt/btcpay-fireblocks-wallet/signer.mjs";
    private const int MaxReplyBytes = WalletRecoveryPackage.MaxBytes;
    private const string UnexpectedReply = "[WALLET_SIGNER] The Dynamic wallet signer could not complete the request. Ask the server administrator to check the signer installation and run the signer probe.";
    public bool IsInstalled => File.Exists(SignerPath);

    public Task<WalletRecoveryData> CreateAsync(string environment, string token, CancellationToken cancellationToken) =>
        InvokeAsync<WalletRecoveryData>(new { operation = "create", environmentId = environment, token }, cancellationToken);

    public async Task VerifyAsync(WalletRecoveryData wallet, string environment, string token, CancellationToken cancellationToken)
    {
        if (!await InvokeAsync<bool>(new { operation = "prove", environmentId = environment, token, wallet }, cancellationToken))
            throw new WalletSetupException(UnexpectedReply);
    }

    private async Task<T> InvokeAsync<T>(object command, CancellationToken cancellationToken)
    {
        if (!IsInstalled)
            throw new WalletSetupException("The optional Dynamic wallet signer is not installed on this BTCPay host.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(75));
        var startInfo = new ProcessStartInfo("node")
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(SignerPath)!,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("--tls-min-v1.3");
        startInfo.ArgumentList.Add(SignerPath);
        // Do not inherit host credentials, Node preloads/options, or proxies.
        startInfo.Environment.Clear();
        if (Environment.GetEnvironmentVariable("PATH") is { } path)
            startInfo.Environment["PATH"] = path;
        using var process = new Process { StartInfo = startInfo };
        var started = false;
        try
        {
            limit.Token.ThrowIfCancellationRequested();
            logger.LogInformation("Wallet signer starting: {Operation}", typeof(T) == typeof(bool) ? "activation proof" : "wallet creation");
            started = process.Start();
            if (!started) throw new InvalidOperationException();
            var discard = process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
            using var output = new MemoryStream();
            try
            {
                // The helper reads stdin through EOF before replying. Observe an
                // oversized response before waiting on a blocked writer.
                await SendAsync(process, command, limit.Token);
                await CopyReplyAsync(process, output, limit.Token);
                await Task.WhenAll(discard, process.WaitForExitAsync(limit.Token));
                if (process.ExitCode != 0) throw new IOException();
                var result = ReadReply<T>(output.GetBuffer().AsMemory(0, (int)output.Length));
                logger.LogInformation("Wallet signer: {Stages}", typeof(T) == typeof(bool) && result is true
                    ? "authenticated > backup validated > wallet located > identity matched > shares reconstructed > challenge signed > signature verified"
                    : typeof(T) == typeof(bool) ? "proof not verified" : "wallet creation returned");
                return result;
            }
            finally { CryptographicOperations.ZeroMemory(output.GetBuffer()); }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            logger.LogWarning("Wallet signer stopped: WALLET_TIMEOUT");
            throw new WalletSetupException("[WALLET_TIMEOUT] BTCPay stopped waiting for the Dynamic wallet signer. Check connectivity from the signer host to Dynamic.");
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or JsonException or IOException or OperationCanceledException)
        {
            logger.LogWarning("Wallet signer stopped: WALLET_SIGNER");
            // Never forward process output, provider error objects or exception chains.
            throw new WalletSetupException(UnexpectedReply);
        }
        finally
        {
            if (started)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception exception) when (exception is InvalidOperationException or Win32Exception) { }
            }
        }
    }

    private T ReadReply<T>(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = WalletRecoveryPackage.Json.MaxDepth });
        var reply = document.RootElement;
        if (reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("error", out var error))
        {
            // Only the entire one-field envelope is a stage failure. Do not
            // echo the code as supplied: even an unknown code may be a secret.
            if (reply.GetPropertyCount() != 1 || error.ValueKind != JsonValueKind.String)
                throw new WalletSetupException(UnexpectedReply);
            var safeMessage = error.GetString() switch
            {
                "WALLET_AUTH" => "[WALLET_AUTH] The wallet token could not authenticate with Dynamic. Verify the dedicated token and selected environment.",
                "WALLET_LOOKUP" => "[WALLET_LOOKUP] The signer could not look up the wallet in Dynamic. Check the selected environment and wallet access.",
                "WALLET_IDENTITY" => "[WALLET_IDENTITY] The wallet identity could not be matched. Verify the original recovery file and selected environment.",
                "WALLET_SHARES" => "[WALLET_SHARES] The signer could not reconstruct the recovery shares. Verify the original file and that the host runs the matching signer version.",
                "WALLET_SIGN" => "[WALLET_SIGN] The Dynamic SDK could not sign the challenge. Ask your Dynamic administrator to check signing policy and service availability.",
                "WALLET_VERIFY" => "[WALLET_VERIFY] The signer could not verify the returned challenge signature against the wallet address. Keep the backup and ask the server administrator to check signer compatibility.",
                "IDENTITY_LOCAL_ENVIRONMENT" => "[IDENTITY_LOCAL_ENVIRONMENT] Backup environment mismatch before lookup.",
                "IDENTITY_LOCAL_METADATA" => "[IDENTITY_LOCAL_METADATA] Backup identity metadata invalid before lookup.",
                "IDENTITY_REMOTE_METADATA" => "[IDENTITY_REMOTE_METADATA] Lookup returned no wallet metadata.",
                "IDENTITY_accountAddress_sameKey" => "[IDENTITY_accountAddress_sameKey] Returned address text differs but decodes to the backup public key. Activation blocked.",
                "IDENTITY_accountAddress_differentKey" => "[IDENTITY_accountAddress_differentKey] None of the recognized decodings matches the backup public key. Activation blocked.",
                "IDENTITY_accountAddress_unrecognizedFormat" => "[IDENTITY_accountAddress_unrecognizedFormat] Returned address is not a recognized 32-byte key encoding. Activation blocked.",
                "IDENTITY_accountAddress_ambiguousEncoding" => "[IDENTITY_accountAddress_ambiguousEncoding] Only one interpretation of the returned address matches. Activation blocked.",
                var code => DescribeIdentityMismatch(code) ?? UnexpectedReply
            };
            // Only host-generated text: never log a helper payload or provider error.
            logger.LogWarning("Wallet signer stopped: {Stage}", safeMessage);
            throw new WalletSetupException(safeMessage);
        }
        return reply.Deserialize<T>(WalletRecoveryPackage.Json) ?? throw new JsonException();
    }

    private static string? DescribeIdentityMismatch(string? code)
    {
        foreach (var field in new[] { "walletId", "accountAddress", "chainName", "thresholdSignatureScheme", "derivationPath", "shareSetId" })
        foreach (var reason in new[] { "remoteMissing", "backupMissing", "different" })
        {
            var known = $"IDENTITY_{field}_{reason}";
            if (code == known) return $"[{known}] Authentication and lookup succeeded. Identity check stopped at {field} ({reason}); no challenge signed.";
        }
        return null;
    }

    private static async Task SendAsync(Process process, object command, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(command, WalletRecoveryPackage.Json);
        try { await process.StandardInput.BaseStream.WriteAsync(bytes, cancellationToken); }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            process.StandardInput.Close();
        }
    }

    private static async Task CopyReplyAsync(Process process, MemoryStream output, CancellationToken cancellationToken)
    {
        var chunk = new byte[4096];
        try
        {
            int read;
            while ((read = await process.StandardOutput.BaseStream.ReadAsync(chunk, cancellationToken)) != 0)
            {
                if (output.Length + read > MaxReplyBytes) throw new IOException();
                output.Write(chunk, 0, read);
            }
        }
        finally { CryptographicOperations.ZeroMemory(chunk); }
    }
}
