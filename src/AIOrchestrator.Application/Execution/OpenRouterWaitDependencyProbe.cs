using System.Security.Cryptography;
using System.Text;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Security;
using AIOrchestrator.Infrastructure.Providers;

namespace AIOrchestrator.Application.Execution;

/// <summary>
/// Read-only revalidation for one explicitly user-approved OpenRouter Free-tier retry.
/// The SQLite dependency stores only account/model/credential-reference hashes.
/// </summary>
public sealed class OpenRouterWaitDependencyProbe : IWaitDependencyProbe
{
    public const string DependencyPrefix = "openrouter-free:";
    public const string SessionConsentRequiredCode = "openrouter_session_consent_required";

    private readonly IProviderAccountStore _accounts;
    private readonly IProviderCredentialAvailabilityProbe _credentialAvailability;
    private readonly OpenRouterProvider _provider;
    private readonly Func<bool> _sessionConsentEnabled;
    private readonly TimeProvider _timeProvider;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    public OpenRouterWaitDependencyProbe(
        IProviderAccountStore accounts,
        IProviderCredentialAvailabilityProbe credentialAvailability,
        OpenRouterProvider provider,
        Func<bool> sessionConsentEnabled,
        TimeProvider? timeProvider = null)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _credentialAvailability = credentialAvailability ?? throw new ArgumentNullException(nameof(credentialAvailability));
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _sessionConsentEnabled = sessionConsentEnabled ?? throw new ArgumentNullException(nameof(sessionConsentEnabled));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public static string ForAccountModel(ProviderAccount account, string modelId)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (!string.Equals(account.ProviderId, OpenRouterProvider.ProviderIdValue, StringComparison.Ordinal) ||
            account.AccountId == Guid.Empty ||
            account.AuthenticationKind != ProviderAuthKind.ApiKey ||
            string.IsNullOrWhiteSpace(account.SecretReferenceId) ||
            !OpenRouterProvider.IsEligibleFreeModelId(modelId))
            throw new ArgumentException("An exact connected OpenRouter API-key account and :free model are required.");

        return DependencyPrefix + account.AccountId.ToString("N") + ":" +
            Hash(modelId) + ":" + Hash(account.SecretReferenceId);
    }

    public async Task<DependencyProbeResult> CheckAsync(
        WaitingTask waitingTask,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(waitingTask);
        if (!TryParse(waitingTask.DependencyId, out var accountId, out var modelHash, out var credentialHash))
            return new(DependencyAvailability.RequiresUserAction, null, "invalid_openrouter_dependency");

        // Cloud retries require fresh session consent after an app restart. This is separate
        // from the original user's confirmation to schedule the one-time retry.
        if (!_sessionConsentEnabled())
            return new(DependencyAvailability.RequiresUserAction, null, SessionConsentRequiredCode);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        var probeToken = timeout.Token;

        ProviderAccount? account;
        try
        {
            account = await _accounts.GetAsync(accountId, probeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new(DependencyAvailability.TemporarilyUnavailable, null, "openrouter_probe_timeout");
        }
        catch (Exception)
        {
            return new(DependencyAvailability.TemporarilyUnavailable, null, "openrouter_account_store_unavailable");
        }

        if (account is null ||
            account.AccountId != accountId ||
            !string.Equals(account.ProviderId, OpenRouterProvider.ProviderIdValue, StringComparison.Ordinal) ||
            account.AuthenticationKind != ProviderAuthKind.ApiKey ||
            account.ConnectionState != ProviderConnectionState.Connected ||
            !FixedTimeHashEquals(account.SecretReferenceId, credentialHash))
            return new(DependencyAvailability.RequiresUserAction, null, "openrouter_account_or_credential_changed");

        try
        {
            if (!await _credentialAvailability.IsAvailableAsync(account, probeToken).ConfigureAwait(false))
                return new(DependencyAvailability.RequiresUserAction, null, "openrouter_credential_unavailable");

            // This official metadata inspection verifies the current Free-tier flag and returns
            // only exact :free models with complete zero-priced model metadata.
            var inspection = await _provider.InspectConnectedAccountAsync(account, probeToken)
                .ConfigureAwait(false);
            var refreshedAccount = await _accounts.GetAsync(accountId, probeToken).ConfigureAwait(false);
            if (refreshedAccount is null ||
                refreshedAccount.AccountId != accountId ||
                !string.Equals(refreshedAccount.SecretReferenceId, account.SecretReferenceId, StringComparison.Ordinal) ||
                refreshedAccount.ConnectionState != ProviderConnectionState.Connected)
                return new(DependencyAvailability.RequiresUserAction, null, "openrouter_account_or_credential_changed");

            if (!inspection.KeyUsage.IsFreeTier ||
                refreshedAccount.Entitlement != EntitlementState.Free ||
                refreshedAccount.Billing != BillingState.FreeAllowance)
                return new(DependencyAvailability.RequiresUserAction, null, "openrouter_free_tier_no_longer_verified");

            var model = inspection.Models.FirstOrDefault(item =>
                FixedTimeHashEquals(item.ModelId, modelHash));
            if (model is null ||
                model.CostClass != CostClass.FreeTierWithLimits ||
                !model.Capabilities.TextInput ||
                !model.Capabilities.TextOutput)
                return new(DependencyAvailability.RequiresUserAction, null, "openrouter_exact_free_model_unavailable");

            var quota = await _provider.GetQuotaEvidenceAsync(
                refreshedAccount, model.ModelId, probeToken).ConfigureAwait(false);
            if (quota is null || quota.AccountId != accountId ||
                !string.Equals(quota.ProviderId, OpenRouterProvider.ProviderIdValue, StringComparison.Ordinal) ||
                !string.Equals(quota.ModelId, model.ModelId, StringComparison.Ordinal) ||
                quota.Confidence != QuotaConfidence.Verified ||
                !quota.IsOfficiallyDocumented)
                return new(DependencyAvailability.TemporarilyUnavailable, null, "openrouter_quota_evidence_unavailable");

            var now = _timeProvider.GetUtcNow();
            if (quota.ObservedAt > now ||
                now - quota.ObservedAt > TimeSpan.FromMinutes(5))
                return new(DependencyAvailability.TemporarilyUnavailable, null, "openrouter_quota_evidence_stale");

            if (quota.RemainingQuota is not int remainingQuota ||
                remainingQuota <= 0 ||
                inspection.KeyUsage.RemainingFreeModelRequests <= 0)
                return new(DependencyAvailability.TemporarilyUnavailable, null, "openrouter_free_quota_exhausted");

            return new(DependencyAvailability.Available, null, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new(DependencyAvailability.TemporarilyUnavailable, null, "openrouter_probe_timeout");
        }
        catch (HttpRequestException exception) when ((int?)exception.StatusCode == 429)
        {
            return new(DependencyAvailability.TemporarilyUnavailable, null, "openrouter_metadata_rate_limited");
        }
        catch (UnauthorizedAccessException)
        {
            return new(DependencyAvailability.RequiresUserAction, null, "openrouter_account_or_credential_changed");
        }
        catch (InvalidDataException)
        {
            return new(DependencyAvailability.RequiresUserAction, null, "openrouter_metadata_invalid");
        }
        catch (Exception)
        {
            return new(DependencyAvailability.TemporarilyUnavailable, null, "openrouter_preflight_unavailable");
        }
    }

    private static bool TryParse(
        string dependencyId,
        out Guid accountId,
        out string modelHash,
        out string credentialHash)
    {
        accountId = Guid.Empty;
        modelHash = string.Empty;
        credentialHash = string.Empty;
        if (string.IsNullOrWhiteSpace(dependencyId) ||
            dependencyId.Length > 256 ||
            !dependencyId.StartsWith(DependencyPrefix, StringComparison.Ordinal))
            return false;

        var parts = dependencyId.Split(':');
        if (parts.Length != 4 ||
            !string.Equals(parts[0] + ":", DependencyPrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(parts[1], "N", out accountId) ||
            !IsSha256(parts[2]) ||
            !IsSha256(parts[3]))
            return false;

        modelHash = parts[2];
        credentialHash = parts[3];
        return true;
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);

    private static bool FixedTimeHashEquals(string value, string expectedHash)
    {
        if (string.IsNullOrEmpty(value) || !IsSha256(expectedHash))
            return false;
        var actual = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        var expected = Convert.FromHexString(expectedHash);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}
