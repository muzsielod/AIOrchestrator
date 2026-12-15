using System.Text.Json;
using AIOrchestrator.Core.Execution;

namespace AIOrchestrator.Application.Execution;

/// <summary>
/// Validates untrusted Implementer JSON as a bounded proposal. Parsing never performs file I/O.
/// </summary>
public static class ImplementationProposalParser
{
    public const int MaximumEdits = 18;
    public const int MaximumFileContentCharacters = 4_000;
    public const int MaximumTotalContentCharacters = 60_000;
    public const int MaximumSummaryCharacters = 500;

    public static ImplementationProposal Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 160_000)
            throw InvalidProposal();

        try
        {
            var normalizedJson = RemoveSingleJsonCodeFence(json);
            using var document = JsonDocument.Parse(normalizedJson, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 8
            });

            var root = document.RootElement;
            EnsureObjectProperties(root, "schemaVersion", "summary", "edits");
            var schemaVersion = root.GetProperty("schemaVersion");
            var summary = root.GetProperty("summary");
            var edits = root.GetProperty("edits");
            if (schemaVersion.ValueKind != JsonValueKind.Number ||
                !schemaVersion.TryGetInt32(out var version) || version != 1 ||
                summary.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(summary.GetString()) ||
                summary.GetString()!.Length > MaximumSummaryCharacters ||
                summary.GetString()!.Any(char.IsControl) ||
                edits.ValueKind != JsonValueKind.Array ||
                edits.GetArrayLength() is < 1 or > MaximumEdits)
                throw InvalidProposal();

            var parsedEdits = new List<ProposedFileEdit>();
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var totalContentCharacters = 0;
            foreach (var item in edits.EnumerateArray())
            {
                EnsureEditObjectProperties(item);
                var pathElement = item.GetProperty("path");
                var operationElement = item.GetProperty("operation");
                var contentElement = item.GetProperty("content");
                if (pathElement.ValueKind != JsonValueKind.String ||
                    operationElement.ValueKind != JsonValueKind.String ||
                    contentElement.ValueKind != JsonValueKind.String)
                    throw InvalidProposal();

                var path = NormalizeAndValidatePath(pathElement.GetString()!);
                if (!paths.Add(path))
                    throw InvalidProposal();

                var operation = operationElement.GetString();
                if (operation is not ("create" or "replace"))
                    throw InvalidProposal();

                // A create operation has no pre-existing file, so an omitted hash is
                // equivalent to null. A replace operation still requires an exact SHA-256.
                string? expectedHash = item.TryGetProperty("expectedSha256", out var hashElement)
                    ? hashElement.ValueKind switch
                    {
                        JsonValueKind.Null => null,
                        JsonValueKind.String => hashElement.GetString(),
                        _ => throw InvalidProposal()
                    }
                    : null;

                if (operation == "create" && expectedHash is not null)
                    throw InvalidProposal();
                if (operation == "replace" &&
                    (expectedHash is null || expectedHash.Length != 64 ||
                     expectedHash.Any(character => !Uri.IsHexDigit(character))))
                    throw InvalidProposal();

                var content = contentElement.GetString()!;
                if (content.Length > MaximumFileContentCharacters ||
                    content.Any(character =>
                        character == '\0' ||
                        (char.IsControl(character) && character is not ('\r' or '\n' or '\t'))))
                    throw InvalidProposal();

                totalContentCharacters += content.Length;
                if (totalContentCharacters > MaximumTotalContentCharacters)
                    throw InvalidProposal();

                parsedEdits.Add(new ProposedFileEdit(
                    path, operation, expectedHash?.ToLowerInvariant(), content));
            }

            return new ImplementationProposal(1, summary.GetString()!, parsedEdits);
        }
        catch (ImplementationProposalFormatException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is JsonException or InvalidOperationException or ArgumentException or
                FormatException or OverflowException)
        {
            throw InvalidProposal();
        }
    }

    private static string RemoveSingleJsonCodeFence(string json)
    {
        var trimmed = json.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
            return trimmed;

        if (!trimmed.EndsWith("```", StringComparison.Ordinal))
            throw InvalidProposal();

        var firstLineEnd = trimmed.IndexOf('\n');
        if (firstLineEnd < 0)
            throw InvalidProposal();

        var language = trimmed[3..firstLineEnd].Trim();
        if (language.Length > 0 && !language.Equals("json", StringComparison.OrdinalIgnoreCase))
            throw InvalidProposal();

        var payload = trimmed[(firstLineEnd + 1)..^3].Trim();
        if (payload.Length == 0 || payload.Contains("```", StringComparison.Ordinal))
            throw InvalidProposal();

        return payload;
    }

    private static void EnsureEditObjectProperties(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw InvalidProposal();

        var required = new HashSet<string>(["path", "operation", "content"], StringComparer.Ordinal);
        var allowed = new HashSet<string>(["path", "operation", "expectedSha256", "content"], StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name) || !seen.Add(property.Name))
                throw InvalidProposal();
        }

        if (required.Any(property => !seen.Contains(property)))
            throw InvalidProposal();
    }

    private static void EnsureObjectProperties(JsonElement element, params string[] allowedProperties)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw InvalidProposal();

        var allowed = new HashSet<string>(allowedProperties, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name) || !seen.Add(property.Name))
                throw InvalidProposal();
        }
        if (seen.Count != allowed.Count)
            throw InvalidProposal();
    }

    private static string NormalizeAndValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 240 ||
            path.Any(char.IsControl) || path.Contains(':'))
            throw InvalidProposal();

        var normalized = path.Replace('\\', '/');
        if (normalized.StartsWith("/", StringComparison.Ordinal))
            throw InvalidProposal();

        var segments = normalized.Split('/');
        if (segments.Any(segment =>
            segment.Length == 0 || segment is "." or ".." ||
            segment.EndsWith(' ') || segment.EndsWith('.') ||
            segment.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0 ||
            IsReservedWindowsName(segment)))
            throw InvalidProposal();

        if (segments.Any(segment =>
            segment.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
            segment.Equals(".ssh", StringComparison.OrdinalIgnoreCase) ||
            segment.Equals(".aws", StringComparison.OrdinalIgnoreCase) ||
            segment.Equals(".azure", StringComparison.OrdinalIgnoreCase) ||
            segment.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
            segment.Contains("credential", StringComparison.OrdinalIgnoreCase)))
            throw InvalidProposal();

        var fileName = segments[^1];
        var lower = fileName.ToLowerInvariant();
        if (lower.StartsWith(".env", StringComparison.Ordinal) ||
            lower.Contains("password", StringComparison.Ordinal) ||
            lower.Contains("api_key", StringComparison.Ordinal) ||
            lower.Contains("apikey", StringComparison.Ordinal) ||
            lower.Contains("access_token", StringComparison.Ordinal) ||
            lower.Contains("refresh_token", StringComparison.Ordinal) ||
            lower is ".netrc" or ".npmrc" or ".pypirc" or ".git-credentials" or
                "id_rsa" or "id_ed25519" or "token" or "token.txt" or "tokens.json" ||
            (lower.StartsWith("appsettings", StringComparison.Ordinal) &&
             lower.EndsWith(".json", StringComparison.Ordinal)) ||
            lower.EndsWith(".secrets.json", StringComparison.Ordinal) ||
            lower.EndsWith(".local.json", StringComparison.Ordinal))
            throw InvalidProposal();

        var extension = Path.GetExtension(fileName);
        if (new[] { ".pem", ".key", ".pfx", ".p12", ".p8", ".jks", ".keystore",
                ".kdbx", ".crt", ".cer", ".der" }
            .Contains(extension, StringComparer.OrdinalIgnoreCase))
            throw InvalidProposal();

        return string.Join('/', segments);
    }

    private static bool IsReservedWindowsName(string segment)
    {
        var name = segment.Split('.')[0];
        return name.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
               Enumerable.Range(1, 9).Any(index =>
                   name.Equals($"COM{index}", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals($"LPT{index}", StringComparison.OrdinalIgnoreCase));
    }

    private static ImplementationProposalFormatException InvalidProposal() =>
        new("The Implementer response did not match the supported, safe file-edit proposal format.");
}

public sealed class ImplementationProposalFormatException(string message) : FormatException(message);
