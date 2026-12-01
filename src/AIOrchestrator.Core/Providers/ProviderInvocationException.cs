namespace AIOrchestrator.Core.Providers;

/// <summary>How far an invocation may have progressed before the provider reported failure.</summary>
public enum ProviderDispatchState
{
    NotDispatched,
    MayHaveBeenDispatched,
    ResponseReceived
}

public enum ProviderInvocationFailureKind
{
    Transient,
    RateLimited,
    Permanent,
    Unknown
}

public sealed class ProviderInvocationException : Exception
{
    public static readonly TimeSpan MaximumRetryAfter = TimeSpan.FromDays(7);

    public ProviderInvocationException(
        string providerId,
        ProviderDispatchState dispatchState,
        ProviderInvocationFailureKind failureKind,
        string diagnosticCode,
        string message,
        TimeSpan? retryAfter = null,
        Exception? innerException = null)
        : base(ValidateMessage(message), innerException)
    {
        if (string.IsNullOrWhiteSpace(providerId) || providerId.Length > 128 ||
            providerId.Any(char.IsControl))
            throw new ArgumentException("Provider ID is invalid.", nameof(providerId));
        if (!Enum.IsDefined(dispatchState))
            throw new ArgumentOutOfRangeException(nameof(dispatchState));
        if (!Enum.IsDefined(failureKind))
            throw new ArgumentOutOfRangeException(nameof(failureKind));
        if (string.IsNullOrWhiteSpace(diagnosticCode) || diagnosticCode.Length > 64 ||
            diagnosticCode.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_')))
            throw new ArgumentException("Diagnostic code is invalid.", nameof(diagnosticCode));
        if (retryAfter is TimeSpan retryDelay && retryDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retryAfter));

        ProviderId = providerId;
        DispatchState = dispatchState;
        FailureKind = failureKind;
        DiagnosticCode = diagnosticCode;
        RetryAfter = retryAfter is null
            ? null
            : retryAfter.Value > MaximumRetryAfter ? MaximumRetryAfter : retryAfter;
    }

    public string ProviderId { get; }
    public ProviderDispatchState DispatchState { get; }
    public ProviderInvocationFailureKind FailureKind { get; }
    public string DiagnosticCode { get; }
    public TimeSpan? RetryAfter { get; }
    public bool IsSafeForAutomaticFailover =>
        DispatchState == ProviderDispatchState.NotDispatched &&
        FailureKind == ProviderInvocationFailureKind.Transient;
    public bool IsDeferrableRateLimit =>
        DispatchState == ProviderDispatchState.ResponseReceived &&
        FailureKind == ProviderInvocationFailureKind.RateLimited;

    private static string ValidateMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message) || message.Length > 256 ||
            message.Any(char.IsControl))
            throw new ArgumentException("A short, content-free failure message is required.", nameof(message));
        return message;
    }
}
