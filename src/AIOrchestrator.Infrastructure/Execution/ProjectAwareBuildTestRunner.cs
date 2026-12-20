using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AIOrchestrator.Infrastructure.Execution;

public enum ProjectCommandKind
{
    Build,
    Test
}

public sealed record ProjectCommandResult(
    string ProjectType,
    ProjectCommandKind Command,
    string CommandDescription,
    int ExitCode,
    bool TimedOut,
    string Output,
    bool OutputTruncated,
    TimeSpan Duration)
{
    public bool Succeeded => ExitCode == 0 && !TimedOut;
}

public interface IProjectAwareBuildTestRunner
{
    Task<ProjectCommandResult> RunAsync(
        string workingDirectory,
        ProjectCommandKind command,
        TimeSpan timeout,
        CancellationToken cancellationToken);
}

/// <summary>
/// Runs only host-defined build/test commands selected from repository manifests.
/// No model-supplied executable, argument list, script name, or shell fragment is accepted.
/// Build files and test suites are executable code; callers must obtain explicit task consent.
/// </summary>
public sealed class ProjectAwareBuildTestRunner : IProjectAwareBuildTestRunner
{
    private const int MaximumOutputCharacters = 1024 * 1024;
    private static readonly TimeSpan MaximumTimeout = TimeSpan.FromMinutes(45);

    public async Task<ProjectCommandResult> RunAsync(
        string workingDirectory,
        ProjectCommandKind command,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        if (!Directory.Exists(workingDirectory))
            throw new DirectoryNotFoundException("The selected project directory does not exist.");
        if (timeout <= TimeSpan.Zero || timeout > MaximumTimeout)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        var root = Path.GetFullPath(workingDirectory);
        var plan = DetectCommand(root, command);
        var startInfo = CreateStartInfo(root, plan);
        foreach (var name in startInfo.Environment.Keys.Where(IsSensitiveEnvironmentVariable).ToArray())
            startInfo.Environment.Remove(name);
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";

        cancellationToken.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = startInfo };
        var stopwatch = Stopwatch.StartNew();
        if (!process.Start())
            throw new InvalidOperationException("The project build/test process could not be started.");

        var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaximumOutputCharacters / 2);
        var stderrTask = ReadBoundedAsync(process.StandardError, MaximumOutputCharacters / 2);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var timedOut = false;

        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
                throw;
            }
            timedOut = true;
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        stopwatch.Stop();
        var output = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(stdout.Text))
            output.AppendLine("=== stdout ===").AppendLine(stdout.Text);
        if (!string.IsNullOrWhiteSpace(stderr.Text))
            output.AppendLine("=== stderr ===").AppendLine(stderr.Text);
        var combined = output.ToString();
        var truncated = stdout.Truncated || stderr.Truncated;
        if (truncated)
            combined += Environment.NewLine + "[output truncated at the 1 MiB application limit]" + Environment.NewLine;

        return new ProjectCommandResult(
            plan.ProjectType, command, plan.Description,
            timedOut ? -1 : process.ExitCode, timedOut, combined, truncated, stopwatch.Elapsed);
    }

    private static CommandPlan DetectCommand(string root, ProjectCommandKind command)
    {
        var solution = Directory.EnumerateFiles(root, "*.sln", SearchOption.TopDirectoryOnly).FirstOrDefault()
            ?? Directory.EnumerateFiles(root, "*.slnx", SearchOption.TopDirectoryOnly).FirstOrDefault();
        if (solution is not null)
        {
            var dotnet = ResolveExecutable("dotnet.exe", "dotnet");
            return new CommandPlan("dotnet", dotnet,
                command == ProjectCommandKind.Build
                    ? ["build", solution, "--configuration", "Release", "--verbosity", "minimal", "--nologo",
                       "--property:RestoreSources=https://api.nuget.org/v3/index.json"]
                    : ["test", solution, "--configuration", "Release", "--verbosity", "minimal", "--nologo",
                       "--property:RestoreSources=https://api.nuget.org/v3/index.json"],
                command == ProjectCommandKind.Build ? "dotnet build solution" : "dotnet test solution");
        }

        var project = Directory.EnumerateFiles(root, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
        if (project is not null)
        {
            var dotnet = ResolveExecutable("dotnet.exe", "dotnet");
            return new CommandPlan("dotnet", dotnet,
                command == ProjectCommandKind.Build
                    ? ["build", project, "--configuration", "Release", "--verbosity", "minimal", "--nologo",
                       "--property:RestoreSources=https://api.nuget.org/v3/index.json"]
                    : ["test", project, "--configuration", "Release", "--verbosity", "minimal", "--nologo",
                       "--property:RestoreSources=https://api.nuget.org/v3/index.json"],
                command == ProjectCommandKind.Build ? "dotnet build project" : "dotnet test project");
        }

        var gradleWrapper = Path.Combine(root, OperatingSystem.IsWindows() ? "gradlew.bat" : "gradlew");
        if (File.Exists(gradleWrapper) && File.Exists(Path.Combine(root, "settings.gradle")) ||
            File.Exists(gradleWrapper) && File.Exists(Path.Combine(root, "settings.gradle.kts")))
        {
            var task = command == ProjectCommandKind.Build ? "assembleDebug" : "testDebugUnitTest";
            return new CommandPlan("android-gradle", gradleWrapper, [task],
                "Gradle wrapper " + task, IsBatchFile: OperatingSystem.IsWindows());
        }

        var packageJson = Path.Combine(root, "package.json");
        if (File.Exists(packageJson))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(packageJson));
            var scripts = document.RootElement.TryGetProperty("scripts", out var value) &&
                value.ValueKind == JsonValueKind.Object ? value : default;
            var scriptName = command == ProjectCommandKind.Build ? "build" : "test";
            if (scripts.ValueKind != JsonValueKind.Object ||
                !scripts.TryGetProperty(scriptName, out var script) ||
                script.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(script.GetString()))
                throw new InvalidOperationException(
                    $"package.json does not define a '{scriptName}' script. No npm command was executed.");

            var npm = ResolveExecutable(OperatingSystem.IsWindows() ? "npm.cmd" : "npm",
                OperatingSystem.IsWindows() ? "npm.exe" : "npm");
            return new CommandPlan("node", npm, ["run", scriptName],
                "npm run " + scriptName, IsBatchFile: OperatingSystem.IsWindows() && npm.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase));
        }

        var pythonProject = File.Exists(Path.Combine(root, "pyproject.toml")) ||
            File.Exists(Path.Combine(root, "pytest.ini")) ||
            Directory.Exists(Path.Combine(root, "tests"));
        if (pythonProject)
        {
            var python = ResolveExecutable(OperatingSystem.IsWindows() ? "python.exe" : "python",
                OperatingSystem.IsWindows() ? "py.exe" : "python3");
            return command == ProjectCommandKind.Build
                ? new CommandPlan("python", python, ["-m", "compileall", "-q", "."], "python -m compileall")
                : new CommandPlan("python", python, ["-m", "pytest", "-q"], "python -m pytest");
        }

        throw new NotSupportedException(
            "No supported project manifest was found. Supported project types are .NET solutions/projects, Android Gradle wrappers, Node package.json projects with build/test scripts, and Python projects with pytest.");
    }

    private static ProcessStartInfo CreateStartInfo(string root, CommandPlan plan)
    {
        var info = new ProcessStartInfo
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (plan.IsBatchFile)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Windows batch wrappers can only run on Windows.");
            var commandProcessor = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            if (!File.Exists(commandProcessor))
                throw new FileNotFoundException("The Windows command processor was not found.");

            // cmd.exe expands percent-delimited variables and interprets shell metacharacters
            // even in quoted command strings. Refuse unusual wrapper paths rather than risking
            // interpretation of an untrusted repository directory name.
            const string shellMetaCharacters = "%!&|<>()^";
            if (plan.Executable.Any(character => shellMetaCharacters.Contains(character, StringComparison.Ordinal)))
                throw new InvalidOperationException(
                    "The Windows batch wrapper path contains command-interpreted characters; execution was blocked.");

            var arguments = plan.Arguments.Count == 0 ? string.Empty : " " + string.Join(" ", plan.Arguments);
            var command = "\"" + plan.Executable + "\"" + arguments;
            info.FileName = commandProcessor;
            info.ArgumentList.Add("/d");
            info.ArgumentList.Add("/s");
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add("\"" + command + "\"");
        }
        else
        {
            info.FileName = plan.Executable;
            foreach (var argument in plan.Arguments)
                info.ArgumentList.Add(argument);
        }
        return info;
    }

    private static string ResolveExecutable(params string[] names)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var name in names)
            {
                try
                {
                    var candidate = Path.Combine(directory.Trim('"'), name);
                    if (File.Exists(candidate))
                        return Path.GetFullPath(candidate);
                }
                catch (ArgumentException) { }
                catch (PathTooLongException) { }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var candidate = Path.Combine(system, names[0]);
            if (File.Exists(candidate))
                return candidate;
        }
        throw new FileNotFoundException(
            $"The required executable ({string.Join(" or ", names)}) was not found on PATH.");
    }

    private static bool IsSensitiveEnvironmentVariable(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var upper = name.ToUpperInvariant();
        if (upper.Contains("TOKEN", StringComparison.Ordinal) ||
            upper.Contains("SECRET", StringComparison.Ordinal) ||
            upper.Contains("PASSWORD", StringComparison.Ordinal) ||
            upper.Contains("CREDENTIAL", StringComparison.Ordinal) ||
            upper.Contains("AUTHORIZATION", StringComparison.Ordinal) ||
            upper.Contains("API_KEY", StringComparison.Ordinal) ||
            upper.Contains("APIKEY", StringComparison.Ordinal) ||
            upper.Contains("PRIVATE_KEY", StringComparison.Ordinal) ||
            upper.Contains("CLIENT_SECRET", StringComparison.Ordinal) ||
            upper.Contains("ACCESS_KEY", StringComparison.Ordinal) ||
            upper.Contains("CONNECTION_STRING", StringComparison.Ordinal) ||
            upper.Contains("CERTIFICATE", StringComparison.Ordinal) ||
            upper.Contains("KUBECONFIG", StringComparison.Ordinal) ||
            upper.Contains("SSH_AUTH_SOCK", StringComparison.Ordinal))
            return true;

        string[] sensitivePrefixes =
        [
            "AWS_", "AZURE_", "ARM_", "GITHUB_", "GH_", "OPENAI_",
            "ANTHROPIC_", "GOOGLE_", "GCP_", "NUGET_", "NPM_", "DOCKER_",
            "ORAS_", "TF_VAR_", "PULUMI_", "DIGITALOCEAN_", "CLOUDFLARE_"
        ];
        return sensitivePrefixes.Any(prefix => upper.StartsWith(prefix, StringComparison.Ordinal)) ||
            upper == "NODE_AUTH_TOKEN" ||
            upper == "COMPOSER_AUTH";
    }

    private static async Task<BoundedText> ReadBoundedAsync(StreamReader reader, int limit)
    {
        var builder = new StringBuilder(Math.Min(limit, 16 * 1024));
        var buffer = new char[8192];
        var truncated = false;
        while (true)
        {
            var read = await reader.ReadAsync(buffer).ConfigureAwait(false);
            if (read == 0)
                break;
            var remaining = limit - builder.Length;
            if (remaining > 0)
                builder.Append(buffer, 0, Math.Min(read, remaining));
            if (read > remaining)
                truncated = true;
        }
        return new BoundedText(builder.ToString(), truncated);
    }

    private sealed record CommandPlan(
        string ProjectType,
        string Executable,
        IReadOnlyList<string> Arguments,
        string Description,
        bool IsBatchFile = false);

    private sealed record BoundedText(string Text, bool Truncated);
}
