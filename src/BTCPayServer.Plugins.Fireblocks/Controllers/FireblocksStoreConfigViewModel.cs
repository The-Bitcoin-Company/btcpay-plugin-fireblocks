using System.ComponentModel.DataAnnotations;
using BTCPayServer.Plugins.Fireblocks.Configuration;

namespace BTCPayServer.Plugins.Fireblocks.Controllers;

public sealed class FireblocksStoreConfigViewModel
{
    public BTCPayServer.Plugins.Fireblocks.Core.VaultBinding? Vault { get; set; }
    public IReadOnlyList<string> VaultAssets { get; set; } = [];
    public string? VaultMessage { get; set; }
    public BTCPayServer.Plugins.Fireblocks.Core.VaultSweepSettings Sweeps { get; set; } = new();
    public IReadOnlyList<BTCPayServer.Plugins.Fireblocks.Core.SweepExchangeAccount> ExchangeAccounts { get; set; } = [];
    public string? ExchangeMessage { get; set; }
    public CoreApiSettings CoreApi { get; set; } = new();
    public bool HasCoreApiKey { get; set; }
    public bool HasCorePrivateKey { get; set; }
    public bool Enabled { get; set; } = true;

    [Display(Name = "Dynamic environment ID")]
    public string EnvironmentId { get; set; } = string.Empty;

    [Display(Name = "Flow API endpoint")]
    public string ApiEndpoint { get; set; } = FireblocksStoreConfig.DefaultApiEndpoint;

    // Blank edit fields bind as null; validate after preserving saved secrets.
    [Display(Name = "Server API token")]
    public string? ApiCredential { get; set; }

    public bool HasApiCredential { get; set; }

    [Display(Name = "Dynamic webhook signing secret")]
    public string? WebhookSecret { get; set; }

    public bool HasWebhookSecret { get; set; }

    [Display(Name = "Acceptable settlement risk states (comma-separated)")]
    public string AcceptedRiskStates { get; set; } = "cleared";

    [Display(Name = "Hosted payment base URL")]
    public string HostedPaymentBaseUrl { get; set; } = FireblocksStoreConfig.DefaultHostedPaymentBaseUrl;

    [Display(Name = "Solana USDC destination address")]
    public string SolanaDestinationAddress { get; set; } = string.Empty;

    [Display(Name = "Maximum payment lifetime (minutes)")]
    public int PaymentExpiryMinutes { get; set; } = 15;
}
