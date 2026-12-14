using System.Text.Json;

namespace AIOrchestrator.Application.Execution;

public sealed record ProjectTaskPlan(
    int SchemaVersion,
    string Summary,
    IReadOnlyList<ProjectTaskPlanItem> Tasks);

public sealed record ProjectTaskPlanItem(
    string Id,
    string Title,
    string Description,
    IReadOnlyList<string> AcceptanceCriteria,
    IReadOnlyList<string> DependsOn,
    IReadOnlyList<string> OwnedPaths);

/// <summary>
/// Validates an untrusted planner response. Provider/model choices, billing policy,
/// approvals and execution permissions are intentionally absent from the plan schema.
/// </summary>
public static class ProjectTaskPlanParser
{
    public const int MaximumTasks = 6;
    public const int MaximumOwnedPathsPerTask = 3;
    public const int MaximumOwnedPaths = MaximumTasks * MaximumOwnedPathsPerTask;
    private const int MaximumJsonCharacters = 48_000;
    private const int MaximumSummaryCharacters = 500;
    private const int MaximumTitleCharacters = 120;
    private const int MaximumDescriptionCharacters = 3_000;
    private const int MaximumCriteria = 8;
    private const int MaximumCriterionCharacters = 300;

    public static ProjectTaskPlan Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaximumJsonCharacters)
            throw InvalidPlan();

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16
            });

            var root = document.RootElement;
            EnsureProperties(root, "schemaVersion", "summary", "tasks");
            if (!root.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 1)
                throw InvalidPlan();

            var summary = ReadBoundedString(root.GetProperty("summary"), MaximumSummaryCharacters);
            var taskArray = root.GetProperty("tasks");
            if (taskArray.ValueKind != JsonValueKind.Array ||
                taskArray.GetArrayLength() is < 1 or > MaximumTasks)
                throw InvalidPlan();

            var tasks = new List<ProjectTaskPlanItem>();
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allPaths = new List<string>();
            foreach (var item in taskArray.EnumerateArray())
            {
                EnsureProperties(item, "id", "title", "description",
                    "acceptanceCriteria", "dependsOn", "ownedPaths");

                var id = ReadBoundedString(item.GetProperty("id"), 48);
                if (!IsValidId(id) || !ids.Add(id))
                    throw InvalidPlan();

                var title = ReadBoundedString(item.GetProperty("title"), MaximumTitleCharacters);
                var description = ReadBoundedString(item.GetProperty("description"), MaximumDescriptionCharacters);
                var criteria = ReadStringArray(item.GetProperty("acceptanceCriteria"),
                    minimum: 1, maximum: MaximumCriteria, MaximumCriterionCharacters);
                var dependencies = ReadStringArray(item.GetProperty("dependsOn"),
                    minimum: 0, maximum: MaximumTasks, 48);
                if (dependencies.Any(dependency => !IsValidId(dependency)) ||
                    dependencies.Distinct(StringComparer.OrdinalIgnoreCase).Count() != dependencies.Count ||
                    dependencies.Any(dependency => string.Equals(dependency, id, StringComparison.OrdinalIgnoreCase)))
                    throw InvalidPlan();

                var ownedPaths = ReadStringArray(item.GetProperty("ownedPaths"),
                    minimum: 1, maximum: MaximumOwnedPathsPerTask, 240)
                    .Select(NormalizeAndValidateOwnedPath)
                    .ToArray();
                if (ownedPaths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ownedPaths.Length)
                    throw InvalidPlan();

                allPaths.AddRange(ownedPaths);
                tasks.Add(new ProjectTaskPlanItem(
                    id, title, description, criteria, dependencies, ownedPaths));
            }

            if (allPaths.Count > MaximumOwnedPaths ||
                allPaths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != allPaths.Count ||
                HasOverlappingPathOwnership(allPaths))
                throw InvalidPlan();

            var taskIds = new HashSet<string>(tasks.Select(task => task.Id), StringComparer.OrdinalIgnoreCase);
            if (tasks.Any(task => task.DependsOn.Any(dependency => !taskIds.Contains(dependency))))
                throw InvalidPlan();
            EnsureAcyclic(tasks);

            return new ProjectTaskPlan(1, summary, tasks);
        }
        catch (ProjectTaskPlanFormatException)
        {
            throw;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or
            ArgumentException or FormatException or OverflowException)
        {
            throw InvalidPlan();
        }
    }

    private static IReadOnlyList<string> ReadStringArray(
        JsonElement element, int minimum, int maximum, int maximumItemCharacters)
    {
        if (element.ValueKind != JsonValueKind.Array ||
            element.GetArrayLength() < minimum || element.GetArrayLength() > maximum)
            throw InvalidPlan();

        var values = new List<string>();
        foreach (var item in element.EnumerateArray())
            values.Add(ReadBoundedString(item, maximumItemCharacters));
        return values;
    }

    private static string ReadBoundedString(JsonElement element, int maximumCharacters)
    {
        if (element.ValueKind != JsonValueKind.String)
            throw InvalidPlan();
        var value = element.GetString();
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximumCharacters ||
            value.Any(char.IsControl))
            throw InvalidPlan();
        return value;
    }

    private static void EnsureProperties(JsonElement element, params string[] expectedProperties)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw InvalidPlan();
        var expected = new HashSet<string>(expectedProperties, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!expected.Contains(property.Name) || !seen.Add(property.Name))
                throw InvalidPlan();
        }
        if (seen.Count != expected.Count)
            throw InvalidPlan();
    }

    private static bool IsValidId(string value) =>
        value.Length is >= 1 and <= 48 &&
        value[0] is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');

    private static string NormalizeAndValidateOwnedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 240 ||
            path.Any(char.IsControl) || path.Contains(':'))
            throw InvalidPlan();

        var normalized = path.Replace('\\', '/');
        if (normalized.StartsWith("/", StringComparison.Ordinal) ||
            normalized.StartsWith("//", StringComparison.Ordinal))
            throw InvalidPlan();

        var segments = normalized.Split('/');
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".." ||
            segment.EndsWith(' ') || segment.EndsWith('.') ||
            segment.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0 ||
            IsReservedWindowsName(segment)))
            throw InvalidPlan();

        foreach (var segment in segments)
        {
            if (segment.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals(".ssh", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals(".aws", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals(".azure", StringComparison.OrdinalIgnoreCase) ||
                segment.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
                segment.Contains("credential", StringComparison.OrdinalIgnoreCase))
                throw InvalidPlan();
        }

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
            (lower.StartsWith("appsettings", StringComparison.Ordinal) && lower.EndsWith(".json", StringComparison.Ordinal)) ||
            lower.EndsWith(".secrets.json", StringComparison.Ordinal) ||
            lower.EndsWith(".local.json", StringComparison.Ordinal))
            throw InvalidPlan();

        var extension = Path.GetExtension(fileName);
        if (new[] { ".pem", ".key", ".pfx", ".p12", ".p8", ".jks", ".keystore",
                ".kdbx", ".crt", ".cer", ".der" }
            .Contains(extension, StringComparer.OrdinalIgnoreCase))
            throw InvalidPlan();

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

    private static bool HasOverlappingPathOwnership(IReadOnlyList<string> paths)
    {
        for (var left = 0; left < paths.Count; left++)
        for (var right = left + 1; right < paths.Count; right++)
        {
            var a = paths[left].TrimEnd('/');
            var b = paths[right].TrimEnd('/');
            if (a.StartsWith(b + "/", StringComparison.OrdinalIgnoreCase) ||
                b.StartsWith(a + "/", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void EnsureAcyclic(IReadOnlyList<ProjectTaskPlanItem> tasks)
    {
        var byId = tasks.ToDictionary(task => task.Id, StringComparer.OrdinalIgnoreCase);
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        void Visit(string id)
        {
            if (state.TryGetValue(id, out var current))
            {
                if (current == 1) throw InvalidPlan();
                if (current == 2) return;
            }

            state[id] = 1;
            foreach (var dependency in byId[id].DependsOn)
                Visit(dependency);
            state[id] = 2;
        }

        foreach (var task in tasks)
            Visit(task.Id);
    }

    private static ProjectTaskPlanFormatException InvalidPlan() =>
        new("The planner output is not a valid, bounded project task plan.");
}

public sealed class ProjectTaskPlanFormatException(string message) : FormatException(message);
