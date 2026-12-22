using System.Globalization;
using System.Numerics;
using BTCPayServer.Payments;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Fireblocks.Configuration;

public sealed record FireblocksConfigurationError(string Field, string Message);

public sealed class FireblocksStoreConfig
{
    public const string DefaultApiEndpoint = "https://app.dynamic.xyz/api/v0";
    public const string DefaultHostedPaymentBaseUrl = "https://pay.dynamicauth.com";
    public const string SolanaChainName = "SOL";
    public const string SolanaChainId = "101";
    public const string UsdcSymbol = "USDC";
    public const string UsdcMint = "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v";
    public const int UsdcDecimals = 6;

    public const string BaseSepoliaChainId = "84532";
    public const string BaseSepoliaUsdc = "0x036CbD53842c5426634e7929541eC2318f3dCF7e";
    public bool UseBaseSepoliaTestnet { get; set; }
    // Reset generation: set by the server, never restored from an API request.
    public string SetupId { get; set; } = string.Empty;
    [JsonIgnore] public string ChainName => UseBaseSepoliaTestnet ? "EVM" : SolanaChainName;
    [JsonIgnore] public string ChainId => UseBaseSepoliaTestnet ? BaseSepoliaChainId : SolanaChainId;
    [JsonIgnore] public string TokenAddress => UseBaseSepoliaTestnet ? BaseSepoliaUsdc : UsdcMint;

    public string EnvironmentId { get; set; } = string.Empty;
    public string ApiEndpoint { get; set; } = DefaultApiEndpoint;

    // Greenfield serializes this same object for includeConfig responses. Newtonsoft's
    // ShouldSerialize hook keeps the credential out of responses while still allowing it
    // to be read from the store's server-side configuration token.
    public string ApiCredential { get; set; } = string.Empty;
    public bool ShouldSerializeApiCredential() => false;

    // Dynamic authenticates the exact webhook bytes with this independent secret.
    // Like the API credential, it is write-only in Greenfield/UI responses.
    public string WebhookSecret { get; set; } = string.Empty;
    public bool ShouldSerializeWebhookSecret() => false;

    public string HostedPaymentBaseUrl { get; set; } = DefaultHostedPaymentBaseUrl;
    public string SolanaDestinationAddress { get; set; } = string.Empty;
    public int PaymentExpiryMinutes { get; set; } = 15;

    // Selecting a rate alone is not consent to charge. Legacy settings remain off.
    public bool MerchantFeeEnabled { get; set; }
    public int MerchantFeeBasisPoints { get; set; } = 20;
    [JsonIgnore] public decimal MerchantFeePercentage =>
        MerchantFeeEnabled && !UseBaseSepoliaTestnet ? MerchantFeeBasisPoints / 10000m : 0m;

    public string? MerchantFeeError() => MerchantFeeBasisPoints is < 0 or > 20
        ? "Merchant fee must be an integer from 0 to 20 basis points (0 disables)."
        : MerchantFeeEnabled && MerchantFeeBasisPoints > 0 && UseBaseSepoliaTestnet
            ? "Merchant fees are available only for live Solana USDC links, not Base Sepolia."
            : null;

    // Store opt-in policy. Reconciliation also requires the documented exact
    // risk state 'cleared'; unknown or unsafe states cannot be enabled here.
    public string AcceptedRiskStates { get; set; } = "cleared";

    public static FireblocksStoreConfig Parse(JToken token, JsonSerializer serializer)
    {
        // Newtonsoft otherwise rounds fractional JSON numbers when binding an int.
        // Inspect every case-insensitive match: binding consumes case variants too.
        if (token is JObject settings)
        {
            var feeFields = settings.Properties().Where(property =>
                property.Name.Equals(nameof(MerchantFeeBasisPoints), StringComparison.OrdinalIgnoreCase)).ToArray();
            if (feeFields.Length > 1 || feeFields.Any(property => property.Value.Type != JTokenType.Integer))
                throw new FormatException("Merchant fee basis points must be one unambiguous JSON integer.");
        }
        return token.ToObject<FireblocksStoreConfig>(serializer)
            ?? throw new FormatException("Invalid Fireblocks configuration");
    }

    public JToken ToStorageToken(JsonSerializer serializer)
    {
        var token = JObject.FromObject(this, serializer);
        token[nameof(ApiCredential)] = ApiCredential;
        token[nameof(WebhookSecret)] = WebhookSecret;
        return token;
    }

    public void PreserveCredential(FireblocksStoreConfig? previous)
    {
        SetupId = previous?.SetupId ?? string.Empty;
        if (string.IsNullOrWhiteSpace(ApiCredential) && previous is not null)
            ApiCredential = previous.ApiCredential;
        if (string.IsNullOrWhiteSpace(WebhookSecret) && previous is not null)
            WebhookSecret = previous.WebhookSecret;
    }

    public IReadOnlySet<string> GetAcceptedRiskStates() =>
        (AcceptedRiskStates ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<FireblocksConfigurationError> Validate(bool allowLocalEndpoints = false)
    {
        var errors = new List<FireblocksConfigurationError>();
        EnvironmentId = (EnvironmentId ?? string.Empty).Trim();
        ApiEndpoint = (ApiEndpoint ?? string.Empty).Trim();
        ApiCredential ??= string.Empty;
        WebhookSecret ??= string.Empty;
        AcceptedRiskStates = (AcceptedRiskStates ?? string.Empty).Trim();
        HostedPaymentBaseUrl = (HostedPaymentBaseUrl ?? string.Empty).Trim();
        SolanaDestinationAddress = (SolanaDestinationAddress ?? string.Empty).Trim();

        if (EnvironmentId.Length is 0 or > 200 || EnvironmentId.Any(char.IsWhiteSpace))
            errors.Add(new(nameof(EnvironmentId), "Enter a valid Dynamic environment ID."));
        if (string.IsNullOrWhiteSpace(ApiCredential))
            errors.Add(new(nameof(ApiCredential), "Enter a server API token with payment-link creation and Flow read access."));
        if (WebhookSecret.Length is < 16 or > 512)
            errors.Add(new(nameof(WebhookSecret), "Enter a webhook signing secret between 16 and 512 characters."));
        var riskStates = GetAcceptedRiskStates();
        if (riskStates.Count == 0 || AcceptedRiskStates.Length > 512 ||
            riskStates.Any(state => state.Length > 64 || state.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-')))
            errors.Add(new(nameof(AcceptedRiskStates), "Enter comma-separated provider risk states using letters, digits, '_' or '-'."));
        ValidateEndpoint(ApiEndpoint, nameof(ApiEndpoint), "API endpoint", allowLocalEndpoints, errors);
        ValidateEndpoint(HostedPaymentBaseUrl, nameof(HostedPaymentBaseUrl), "Hosted payment base URL", allowLocalEndpoints, errors);
        if (UseBaseSepoliaTestnet ? !IsValidEvmAddress(SolanaDestinationAddress) : !IsValidSolanaAddress(SolanaDestinationAddress))
            errors.Add(new(nameof(SolanaDestinationAddress), UseBaseSepoliaTestnet
                ? "Enter a nonzero EVM receiving address (0x followed by 40 hexadecimal digits)."
                : "Enter a valid base58 Solana address (32 bytes)."));
        if (PaymentExpiryMinutes is < 1 or > 525_600)
            errors.Add(new(nameof(PaymentExpiryMinutes), "Payment expiry must be between 1 minute and 365 days."));
        if (MerchantFeeBasisPoints == 0)
            MerchantFeeEnabled = false;
        if (MerchantFeeError() is { } feeError)
            errors.Add(new(nameof(MerchantFeeBasisPoints), feeError));
        return errors;
    }

    private static void ValidateEndpoint(
        string value,
        string field,
        string displayName,
        bool allowLocalEndpoints,
        ICollection<FireblocksConfigurationError> errors)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            errors.Add(new(field, $"{displayName} must be an absolute HTTP(S) URL without credentials, query, or fragment."));
            return;
        }

        // Plain HTTP is intended only for deterministic local fakes. Real provider
        // credentials must always use TLS.
        if (uri.Scheme == Uri.UriSchemeHttp &&
            (!allowLocalEndpoints || (!uri.IsLoopback && !string.Equals(uri.Host, "flow-fake", StringComparison.OrdinalIgnoreCase))))
            errors.Add(new(field, $"{displayName} must use HTTPS unless the explicitly enabled local fake is in use."));
    }

    // Hexadecimal case does not change an EVM address; Solana base58 remains case-sensitive.
    public static bool AddressEquals(string chainName, string? expected, string? actual) =>
        string.Equals(expected, actual, chainName == "EVM" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public static bool IsValidEvmAddress(string value) =>
        value.Length == 42 && value.StartsWith("0x", StringComparison.Ordinal) &&
        value[2..].All(char.IsAsciiHexDigit) && value[2..].Any(c => c != '0');

    public static string? NetworkChangeError(FireblocksStoreConfig config, FireblocksStoreConfig? previous) =>
        previous is not null && previous.UseBaseSepoliaTestnet != config.UseBaseSepoliaTestnet
            ? "Use Reset Fireblocks setup and change network; ordinary saves cannot change network."
            : null;

    public static bool IsValidSolanaAddress(string value)
    {
        const string alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
        if (value.Length is < 32 or > 44)
            return false;

        var number = BigInteger.Zero;
        foreach (var character in value)
        {
            var digit = alphabet.IndexOf(character);
            if (digit < 0)
                return false;
            number = (number * 58) + digit;
        }

        var bytes = number.IsZero ? [] : number.ToByteArray(isUnsigned: true, isBigEndian: true);
        var leadingZeroes = value.TakeWhile(c => c == '1').Count();
        return bytes.Length + leadingZeroes == 32;
    }

    public static string FormatUsd(decimal amount)
    {
        if (amount <= 0 || decimal.Round(amount, 2) != amount)
            throw new ArgumentException("Fireblocks payment links require a positive USD amount with at most two decimals.", nameof(amount));
        return amount.ToString("0.00", CultureInfo.InvariantCulture);
    }
}
