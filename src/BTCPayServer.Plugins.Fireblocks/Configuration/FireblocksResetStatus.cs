using BTCPayServer.Plugins.Fireblocks.Data;

namespace BTCPayServer.Plugins.Fireblocks.Configuration;

public sealed record FireblocksResetBlocker(string AttemptId, string InvoiceId, FlowAttemptState State,
    string Evidence, DateTimeOffset? OverrideAvailableAt, bool CanOverride);

public sealed record FireblocksResetStatus(IReadOnlyList<FireblocksResetBlocker> Attempts, string? LegacyBlocker)
{
    public static FireblocksResetStatus Empty { get; } = new([], null);
    public bool CanOverride => Attempts.Count != 0 && Attempts.All(a => a.CanOverride) && LegacyBlocker is null;
    // IDs are local correlation identifiers, never provider flow IDs or payer URLs.
    public string Confirmation => string.Join(",", Attempts.Select(a => a.AttemptId).Order(StringComparer.Ordinal));
}
