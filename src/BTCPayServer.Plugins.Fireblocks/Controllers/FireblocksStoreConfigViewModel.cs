using System.ComponentModel.DataAnnotations;
using BTCPayServer.Plugins.Fireblocks.Configuration;
using BTCPayServer.Plugins.Fireblocks.Wallets;

namespace BTCPayServer.Plugins.Fireblocks.Controllers;

public sealed class FireblocksStoreConfigViewModel
{
    public FireblocksResetStatus ResetStatus { get; set; } = FireblocksResetStatus.Empty;
    public bool Enabled { get; set; } = true;
    public bool IsConfigured { get; set; }
    public bool SavedTestnet { get; set; }
    public bool UseBaseSepoliaTestnet { get; set; }
    public string SetupId { get; set; } = string.Empty;
    public StoreWalletStatus? Wallet { get; set; }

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

    [Display(Name = "USDC receiving address")]
    public string SolanaDestinationAddress { get; set; } = string.Empty;

    [Display(Name = "Maximum payment lifetime (minutes)")]
    public int PaymentExpiryMinutes { get; set; } = 15;
}
