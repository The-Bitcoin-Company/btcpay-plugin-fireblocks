using System.Security.Cryptography;
using System.Text.Json;
using BTCPayServer.Plugins.Fireblocks.Configuration;

namespace BTCPayServer.Plugins.Fireblocks.Wallets;

public sealed class WalletSetupException(string message) : Exception(message);

// Keep the full SDK object, including fields not understood by the plugin.
// The v1 share representation losslessly encodes Ed25519 bytes as base64.
public sealed class WalletRecoveryData
{
    public string? EnvironmentId { get; init; }
    public JsonElement WalletMetadata { get; init; }
    public JsonElement ExternalServerKeyShares { get; init; }

    public string Validate(string expectedEnvironment)
    {
        if (EnvironmentId != expectedEnvironment)
            throw new WalletSetupException("The recovery package belongs to a different Dynamic wallet environment.");
        var address = Text(WalletMetadata, "accountAddress");
        if (address is null || !FireblocksStoreConfig.IsValidSolanaAddress(address) ||
            Text(WalletMetadata, "chainName") != "SVM" || Text(WalletMetadata, "thresholdSignatureScheme") != "TWO_OF_TWO" ||
            string.IsNullOrWhiteSpace(Text(WalletMetadata, "walletId")) ||
            !WalletMetadata.TryGetProperty("externalServerKeySharesBackupInfo", out var pointers) || pointers.ValueKind != JsonValueKind.Object ||
            ExternalServerKeyShares.ValueKind != JsonValueKind.Array || ExternalServerKeyShares.GetArrayLength() == 0)
            throw new WalletSetupException("The recovery data is not a supported Dynamic Solana wallet with complete recovery metadata.");
        return address;
    }

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

public static class WalletRecoveryPackage
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 32 };
    public const int MaxBytes = 128 * 1024;
    private static ReadOnlySpan<byte> Magic => "FBWALLET"u8;
    private const byte Version = 1;
    private const int VersionOffset = 8, SaltOffset = 9, NonceOffset = 25, TagOffset = 37, PayloadOffset = 53;
    private const int Iterations = 600_000;

    public static void ValidatePassphrase(string? passphrase)
    {
        if (passphrase is null || passphrase.Length is < 16 or > 256 || string.IsNullOrWhiteSpace(passphrase))
            throw new WalletSetupException("Enter a strong recovery passphrase of 16 to 256 characters.");
    }

    public static byte[] Encrypt(WalletRecoveryData wallet, string passphrase)
    {
        ValidatePassphrase(passphrase);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(wallet, Json);
        try
        {
            if (plaintext.Length > MaxBytes - PayloadOffset)
                throw new WalletSetupException("The wallet data exceeds the recovery package size limit.");
            var package = new byte[PayloadOffset + plaintext.Length];
            var header = package.AsSpan();
            Magic.CopyTo(header);
            header[VersionOffset] = Version;
            RandomNumberGenerator.Fill(header[SaltOffset..TagOffset]);
            Span<byte> key = stackalloc byte[32];
            try
            {
                Rfc2898DeriveBytes.Pbkdf2(passphrase, header[SaltOffset..NonceOffset], key, Iterations, HashAlgorithmName.SHA256);
                using var aes = new AesGcm(key, PayloadOffset - TagOffset);
                aes.Encrypt(header[NonceOffset..TagOffset], plaintext, header[PayloadOffset..], header[TagOffset..PayloadOffset], header[..TagOffset]);
                return package;
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public static WalletRecoveryData Decrypt(ReadOnlySpan<byte> package, string passphrase)
    {
        ValidatePassphrase(passphrase);
        if (package.Length is <= PayloadOffset or > MaxBytes || !package[..VersionOffset].SequenceEqual(Magic))
            throw new WalletSetupException("Choose a valid Fireblocks wallet recovery package.");
        if (package[VersionOffset] != Version)
            throw new WalletSetupException("This recovery package version is not supported.");
        Span<byte> key = stackalloc byte[32];
        var plaintext = new byte[package.Length - PayloadOffset];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(passphrase, package[SaltOffset..NonceOffset], key, Iterations, HashAlgorithmName.SHA256);
            using var aes = new AesGcm(key, PayloadOffset - TagOffset);
            aes.Decrypt(package[NonceOffset..TagOffset], package[PayloadOffset..], package[TagOffset..PayloadOffset], plaintext, package[..TagOffset]);
            return JsonSerializer.Deserialize<WalletRecoveryData>(plaintext, Json)
                ?? throw new WalletSetupException("The recovery package contains no wallet.");
        }
        catch (CryptographicException)
        {
            throw new WalletSetupException("The recovery package could not be authenticated. Check the passphrase and file integrity.");
        }
        catch (JsonException)
        {
            throw new WalletSetupException("The recovery package contains invalid wallet data.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
