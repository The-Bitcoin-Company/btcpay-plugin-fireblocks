using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using NBitcoin.DataEncoders;
using BTCPayServer.Plugins.Fireblocks.Configuration;

namespace BTCPayServer.Plugins.Fireblocks.Flow;

// Read-only address encoding/ATA derivation, not a wallet or signer.
public static class SolanaAddress
{
    public const string TokenProgram = "TokenkegQfeZyiNwAJbNbGKPFXCWuBvf9Ss623VQ5DA";
    public const string AssociatedProgram = "ATokenGPvbdGVxr1b2hvZbsiqW5xWH25efTNsLJA8knL";

    public static bool IsCanonical(string? value, int bytes)
    {
        if (value is null || value.Length == 0 || value.Length > bytes * 2) return false;
        try
        {
            var decoded = Encoders.Base58.DecodeData(value);
            return decoded.Length == bytes && Encoders.Base58.EncodeData(decoded) == value;
        }
        catch (FormatException) { return false; }
    }

    public static string AssociatedTokenAccount(string owner)
    {
        var seeds = Encoders.Base58.DecodeData(owner).Concat(Encoders.Base58.DecodeData(TokenProgram))
            .Concat(Encoders.Base58.DecodeData(FireblocksStoreConfig.UsdcMint)).ToArray();
        var program = Encoders.Base58.DecodeData(AssociatedProgram);
        for (var bump = 255; bump >= 0; bump--)
        {
            var hash = SHA256.HashData(seeds.Concat(new[] { (byte)bump }).Concat(program)
                .Concat(Encoding.ASCII.GetBytes("ProgramDerivedAddress")).ToArray());
            if (!IsOnCurve(hash)) return Encoders.Base58.EncodeData(hash);
        }
        throw new InvalidOperationException("No associated token address.");
    }

    // Solana's PDA rule tests Edwards decompression, not subgroup/signing-key validity.
    // Standard compressed Edwards25519 point-existence check (including small-order points).
    private static bool IsOnCurve(byte[] encoded)
    {
        var bytes = (byte[])encoded.Clone();
        bytes[31] &= 127;
        var p = (BigInteger.One << 255) - 19;
        var y = new BigInteger(bytes, isUnsigned: true, isBigEndian: false);
        if (y >= p) return false;
        var y2 = y * y % p;
        var d = (p - 121665) * BigInteger.ModPow(121666, p - 2, p) % p;
        var denominator = (d * y2 + 1) % p;
        if (denominator == 0) return false;
        var x2 = (y2 + p - 1) * BigInteger.ModPow(denominator, p - 2, p) % p;
        return x2 == 0 || BigInteger.ModPow(x2, (p - 1) / 2, p) == 1;
    }
}
