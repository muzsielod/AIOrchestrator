using System.Security.Cryptography;
using System.Text;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Application.Accounts;

/// <summary>
/// Verifies the actual project that owns the connected Gemini API key, then reads
/// billing for that same project. This diagnostic never changes eligibility or routing.
/// </summary>
public sealed class GoogleCloudGeminiProjectVerificationService
{
    private const int MaximumApiKeyCharacters = 2048;
    private const string QuotaExplanation =
        "Gemini model-specific requests-per-minute, input-tokens-per-minute, requests-per-day limits, " +
        "and remaining Free-tier allowance are not verified by this diagnostic. Google AI Studio remains " +
        "the source for active Gemini API limits. Generic Cloud Monitoring quota metrics are not assumed " +
        "to identify model-specific Free-tier allowance. Service Usage exposes configured limits, while the " +
        "Cloud Monitoring rate-usage series are project/quota-metric observations and are not subtracted " +
        "from model-dimensioned limits. Missing or delayed samples are not treated as zero.";

    private readonly GeminiDeveloperApiConnectionService _gemini;
    private readonly GoogleCloudBillingConnectionService _googleCloud;
    private readonly ISecretStore _secrets;
    private readonly IGoogleCloudApiKeyProjectReader _apiKeyProjectReader;
    private readonly IGoogleCloudProjectIdentityReader _projectIdentityReader;
    private readonly IGoogleCloudProjectBillingReader _billingReader;
    private readonly IGoogleCloudGeminiQuotaDiagnosticsReader _quotaDiagnosticsReader;

    public GoogleCloudGeminiProjectVerificationService(
        GeminiDeveloperApiConnectionService gemini,
        GoogleCloudBillingConnectionService googleCloud,
        ISecretStore secrets,
        IGoogleCloudApiKeyProjectReader apiKeyProjectReader,
        IGoogleCloudProjectIdentityReader projectIdentityReader,
        IGoogleCloudProjectBillingReader billingReader,
        IGoogleCloudGeminiQuotaDiagnosticsReader quotaDiagnosticsReader)
    {
        _gemini = gemini ?? throw new ArgumentNullException(nameof(gemini));
        _googleCloud = googleCloud ?? throw new ArgumentNullException(nameof(googleCloud));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _apiKeyProjectReader = apiKeyProjectReader ?? throw new ArgumentNullException(nameof(apiKeyProjectReader));
        _projectIdentityReader = projectIdentityReader ?? throw new ArgumentNullException(nameof(projectIdentityReader));
        _billingReader = billingReader ?? throw new ArgumentNullException(nameof(billingReader));
        _quotaDiagnosticsReader = quotaDiagnosticsReader ?? throw new ArgumentNullException(nameof(quotaDiagnosticsReader));
    }

    public async Task<GoogleCloudGeminiProjectVerificationResult> VerifyAsync(
        CancellationToken cancellationToken)
    {
        var geminiAccount = await _gemini.GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        if (geminiAccount is null ||
            geminiAccount.ConnectionState != ProviderConnectionState.Connected ||
            geminiAccount.AuthenticationKind != ProviderAuthKind.ApiKey ||
            !string.Equals(geminiAccount.ProviderId, GeminiDeveloperApiConnectionService.ProviderId,
                StringComparison.Ordinal))
            throw new InvalidOperationException("Connect a Gemini Developer API key before verifying its Google Cloud project.");

        var apiKey = await _secrets.RetrieveAsync(
            geminiAccount.SecretReferenceId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(apiKey) ||
            apiKey.Length > MaximumApiKeyCharacters ||
            apiKey.Any(char.IsControl))
            throw new InvalidOperationException("The connected Gemini API key is unavailable or invalid in Windows Credential Manager.");

        var cloudAccount = await _googleCloud.GetConnectedAccountAsync(cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Connect the Google Cloud read-only account before verifying the Gemini key's project.");
        var accessToken = await _googleCloud.GetReadOnlyAccessTokenAsync(cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new InvalidOperationException("Google did not provide a usable read-only access token.");

        // Resolve the owner from Google's API key resource. Never substitute a
        // user-entered project ID in this verification path.
        var binding = await _apiKeyProjectReader.LookupProjectAsync(
            apiKey, accessToken, cancellationToken).ConfigureAwait(false);
        var project = await _projectIdentityReader.GetProjectAsync(
            binding.ProjectNumber, accessToken, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(project.ProjectNumber, binding.ProjectNumber, StringComparison.Ordinal))
            throw new InvalidDataException("The resolved Google Cloud project did not match the Gemini API key owner.");

        var billing = await _billingReader.GetBillingStatusAsync(
            project.ProjectId, accessToken, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(billing.ProjectId, project.ProjectId, StringComparison.Ordinal))
            throw new InvalidDataException("The Cloud Billing response did not match the Gemini API key's owning project.");

        var quotaDiagnostics = await _quotaDiagnosticsReader.ReadAsync(
            project.ProjectNumber, project.ProjectId, accessToken, cancellationToken).ConfigureAwait(false);

        // Account and credential replacement during remote checks invalidates the observation.
        var currentGemini = await _gemini.GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        var currentCloud = await _googleCloud.GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        if (currentGemini is null || currentGemini.AccountId != geminiAccount.AccountId ||
            !string.Equals(currentGemini.SecretReferenceId, geminiAccount.SecretReferenceId, StringComparison.Ordinal) ||
            currentCloud is null || currentCloud.AccountId != cloudAccount.AccountId ||
            !string.Equals(currentCloud.SecretReferenceId, cloudAccount.SecretReferenceId, StringComparison.Ordinal))
            throw new UnauthorizedAccessException(
                "A connected Google account or credential changed during Gemini project verification. Run the check again.");

        var currentKey = await _secrets.RetrieveAsync(
            currentGemini.SecretReferenceId, cancellationToken).ConfigureAwait(false);
        if (!FixedTimeEquals(apiKey, currentKey))
            throw new UnauthorizedAccessException(
                "The Gemini API key changed during project verification. Run the check again.");

        return new GoogleCloudGeminiProjectVerificationResult(
            project.ProjectNumber, project.ProjectId, billing.BillingEnabled, billing.CheckedAt,
            GeminiQuotaConfidence.Unknown, QuotaExplanation, quotaDiagnostics);
    }

    private static bool FixedTimeEquals(string expected, string? actual)
    {
        if (string.IsNullOrEmpty(actual)) return false;
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        return expectedBytes.Length == actualBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }
}
