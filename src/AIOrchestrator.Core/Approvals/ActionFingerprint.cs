using System.Security.Cryptography;
using System.Text;

namespace AIOrchestrator.Core.Approvals;

/// <summary>Creates a stable SHA-256 fingerprint for the immutable action details.</summary>
public static class ActionFingerprint
{
    public static string Create(
        ProposedActionKind kind,
        string target,
        string summary,
        DateTimeOffset expiresAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(summary);

        var canonical = string.Join("\n",
            ((int)kind).ToString(System.Globalization.CultureInfo.InvariantCulture),
            target.Trim(),
            summary.Trim(),
            expiresAt.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture));

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    public static bool IsValid(ProposedAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var expected = Create(action.Kind, action.Target, action.Summary, action.ExpiresAt);
        try
        {
            return CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(expected),
                Convert.FromHexString(action.ActionHash));
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
