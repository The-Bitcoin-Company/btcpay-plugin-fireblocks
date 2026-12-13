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

public sealed class DynamicWalletSdk : IDynamicWalletSdk
{
    private const string SignerPath = "/opt/btcpay-fireblocks-wallet/signer.mjs";
    private const int MaxReplyBytes = WalletRecoveryPackage.MaxBytes;
    public bool IsInstalled => File.Exists(SignerPath);

    public Task<WalletRecoveryData> CreateAsync(string environment, string token, CancellationToken cancellationToken) =>
        InvokeAsync<WalletRecoveryData>(new { operation = "create", environmentId = environment, token }, cancellationToken);

    public async Task VerifyAsync(WalletRecoveryData wallet, string environment, string token, CancellationToken cancellationToken)
    {
        if (!await InvokeAsync<bool>(new { operation = "prove", environmentId = environment, token, wallet }, cancellationToken))
            throw new WalletSetupException("The wallet signing proof did not verify.");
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
                return JsonSerializer.Deserialize<T>(output.GetBuffer().AsSpan(0, (int)output.Length), WalletRecoveryPackage.Json)
                    ?? throw new JsonException();
            }
            finally { CryptographicOperations.ZeroMemory(output.GetBuffer()); }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or JsonException or IOException or OperationCanceledException)
        {
            // Never forward process output, provider error objects or exception chains.
            throw new WalletSetupException("The Dynamic wallet signer could not complete the request. Check the signer installation, wallet token, environment and Dynamic Console policies.");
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
