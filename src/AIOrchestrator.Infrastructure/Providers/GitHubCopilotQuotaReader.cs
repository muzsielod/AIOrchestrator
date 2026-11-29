using Microsoft.Copilot;

namespace AIOrchestrator.Infrastructure.Providers;

/// <summary>
/// A read-only adapter for the official Copilot account quota RPC. It deliberately
/// does not create a session or send a prompt. Quota visibility alone is not proof
/// that additional paid usage is disabled, so this adapter never authorizes inference.
/// </summary>
public sealed class GitHubCopilotQuotaReader
{
    public async Task<CopilotQuotaObservation> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await using var client = new CopilotClient(
            new CopilotClientOptions { Mode = CopilotClientMode.Empty });

        await client.StartAsync();
        var result = await client.Rpc.Account.GetQuotaAsync();
        cancellationToken.ThrowIfCancellationRequested();

        if (!result.QuotaSnapshots.TryGetValue("premium_interactions", out var premium))
        {
            return CopilotQuotaObservation.Unknown(
                "Copilot did not return a premium_interactions quota snapshot.");
        }

        var entitlement = Convert.ToInt64(premium.EntitlementRequests);
        var used = Convert.ToInt64(premium.UsedRequests);
        var remainingPercentage = Convert.ToDecimal(premium.RemainingPercentage);
        var resetDate = DateTimeOffset.TryParse(
            premium.ResetDate, out var parsedReset) ? parsedReset : null;

        long? remainingRequests = entitlement < 0
            ? null
            : Math.Max(0, entitlement - used);

        return new CopilotQuotaObservation(
            IsKnown: true,
            EntitlementRequests: entitlement,
            UsedRequests: used,
            RemainingRequests: remainingRequests,
            RemainingPercentage: remainingPercentage,
            ResetDate: resetDate,
            Diagnostic: null,
            InferenceAuthorized: false);
    }
}

public sealed record CopilotQuotaObservation(
    bool IsKnown,
    long? EntitlementRequests,
    long? UsedRequests,
    long? RemainingRequests,
    decimal? RemainingPercentage,
    DateTimeOffset? ResetDate,
    string? Diagnostic,
    bool InferenceAuthorized)
{
    public static CopilotQuotaObservation Unknown(string diagnostic) =>
        new(false, null, null, null, null, null, diagnostic, false);
}
