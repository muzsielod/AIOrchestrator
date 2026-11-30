using System.Globalization;
using AIOrchestrator.Core.Approvals;

namespace AIOrchestrator.Application.Approvals;

/// <summary>Creates a reviewable, exact-action approval request. It never invokes a provider.</summary>
public sealed class PaidCallApprovalService
{
    private readonly IApprovalService _approvals;
    private readonly TimeProvider _clock;

    public PaidCallApprovalService(IApprovalService approvals, TimeProvider? clock = null)
    {
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<ApprovalRecord> RequestAsync(
        string provider,
        string model,
        string reason,
        decimal? estimatedCost,
        string? currency,
        CancellationToken cancellationToken)
    {
        provider = ValidateText(provider, nameof(provider), 80);
        model = ValidateText(model, nameof(model), 160);
        reason = ValidateText(reason, nameof(reason), 500);

        if (estimatedCost is < 0)
            throw new ArgumentOutOfRangeException(nameof(estimatedCost));
        if (estimatedCost is not null)
        {
            currency = ValidateText(currency, nameof(currency), 3).ToUpperInvariant();
            if (currency.Length != 3 || currency.Any(c => c is < 'A' or > 'Z'))
                throw new ArgumentException("Currency must be a three-letter ISO-style code.", nameof(currency));
        }
        else
        {
            currency = null;
        }

        var target = $"{provider}/{model}";
        var estimate = estimatedCost is null
            ? "Estimated cost: UNKNOWN (not a free route)."
            : $"Estimated cost: {estimatedCost.Value.ToString("0.####", CultureInfo.InvariantCulture)} {currency} (estimate only; actual charges may differ).";
        var summary = $"Paid/uncertain provider call requested. {estimate} Reason: {reason}";
        var expiresAt = _clock.GetUtcNow().AddMinutes(5);
        var action = new ProposedAction(Guid.NewGuid(), ProposedActionKind.PaidProviderCall,
            target, summary, string.Empty, expiresAt);
        action = action with
        {
            ActionHash = ActionFingerprint.Create(action.Kind, action.Target, action.Summary, action.ExpiresAt)
        };

        return await _approvals.RequestApprovalAsync(action, cancellationToken).ConfigureAwait(false);
    }

    private static string ValidateText(string value, string parameter, int maximumLength)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameter);
        var normalized = value.Trim();
        if (normalized.Length > maximumLength || normalized.Any(char.IsControl))
            throw new ArgumentException("Value is too long or contains control characters.", parameter);
        return normalized;
    }
}
