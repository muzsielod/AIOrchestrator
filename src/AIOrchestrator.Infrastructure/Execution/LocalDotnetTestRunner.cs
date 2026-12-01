using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace AIOrchestrator.Infrastructure.Execution;

public sealed record DotnetTestRunResult(
    int ExitCode,
    bool TimedOut,
    string Output,
    bool OutputTruncated,
    TimeSpan Duration)
{
    public bool Succeeded => ExitCode == 0 && !TimedOut;
}

public interface ILocalDotnetTestRunner
{
    Task<DotnetTestRunResult> RunAsync(
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken);
}

/// <summary>
/// Executes one fixed .NET test command without a shell, restoring only from the public NuGet.org feed.
/// Repositories can still execute project-defined MSBuild targets and tests,
/// so the UI must obtain explicit user consent before invoking this runner.
/// </summary>
public sealed class LocalDotnetTestRunner : ILocalDotnetTestRunner
{
    private const int MaximumOutputCharacters = 512 * 1024;
    private static readonly Regex SensitiveEnvironmentVariable = new(
        "(TOKEN|SECRET|PASSWORD|CREDENTIAL|AUTHORIZATION|BEARER|API.?KEY|ACCESS.?KEY|PRIVATE.?KEY|(^|_)PAT($|_)|FEED.*ENDPOINT)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly string? _configuredExecutablePath;

    public LocalDotnetTestRunner(string? dotnetExecutablePath = null)
    {
        _configuredExecutablePath = string.IsNullOrWhiteSpace(dotnetExecutablePath)
            ? null
            : Path.GetFullPath(dotnetExecutablePath);
    }

    public async Task<DotnetTestRunResult> RunAsync(
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        if (!Directory.Exists(workingDirectory))
            throw new DirectoryNotFoundException("The selected worktree directory does not exist.");
        if (!File.Exists(Path.Combine(workingDirectory, "AIOrchestrator.sln")))
            throw new FileNotFoundException("The fixed AIOrchestrator solution was not found in the worktree.");
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(20))
            throw new ArgumentOutOfRangeException(nameof(timeout));

        cancellationToken.ThrowIfCancellationRequested();
        var executable = ResolveDotnetExecutable();
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = Path.GetFullPath(workingDirectory),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        startInfo.ArgumentList.Add("test");
        startInfo.ArgumentList.Add("AIOrchestrator.sln");
        startInfo.ArgumentList.Add("--configuration");
        startInfo.ArgumentList.Add("Release");
        startInfo.ArgumentList.Add("--verbosity");
        startInfo.ArgumentList.Add("minimal");
        startInfo.ArgumentList.Add("--nologo");
        startInfo.ArgumentList.Add("--property:RestoreSources=https://api.nuget.org/v3/index.json");

        foreach (var variable in startInfo.Environment.Keys
            .Where(name => SensitiveEnvironmentVariable.IsMatch(name))
            .ToArray())
            startInfo.Environment.Remove(variable);

        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";

        using var process = new Process { StartInfo = startInfo };
        var stopwatch = Stopwatch.StartNew();
        if (!process.Start())
            throw new InvalidOperationException("The .NET test runner could not be started.");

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
            combined += Environment.NewLine + "[test output truncated at the application size limit]" + Environment.NewLine;

        return new DotnetTestRunResult(
            timedOut ? -1 : process.ExitCode,
            timedOut,
            combined,
            truncated,
            stopwatch.Elapsed);
    }

    private string ResolveDotnetExecutable()
    {
        if (_configuredExecutablePath is not null)
        {
            if (File.Exists(_configuredExecutablePath)) return _configuredExecutablePath;
            throw new FileNotFoundException("The configured dotnet executable was not found.", _configuredExecutablePath);
        }

        var executableName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var candidate = Path.Combine(directory.Trim('"'), executableName);
                    if (File.Exists(candidate))
                        return Path.GetFullPath(candidate);
                }
                catch (ArgumentException) { }
                catch (PathTooLongException) { }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var candidate = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException(
            OperatingSystem.IsWindows()
                ? "The .NET SDK was not found. Install the .NET 10 SDK and restart AI Orchestrator."
                : "The .NET SDK was not found on PATH.");
    }

    private static async Task<BoundedText> ReadBoundedAsync(StreamReader reader, int maximumCharacters)
    {
        var builder = new StringBuilder(Math.Min(maximumCharacters, 16 * 1024));
        var buffer = new char[8192];
        var truncated = false;

        while (true)
        {
            var read = await reader.ReadAsync(buffer).ConfigureAwait(false);
            if (read == 0) break;
            var remaining = maximumCharacters - builder.Length;
            if (remaining > 0)
                builder.Append(buffer, 0, Math.Min(read, remaining));
            if (read > remaining)
                truncated = true;
        }

        return new BoundedText(builder.ToString(), truncated);
    }

    private sealed record BoundedText(string Text, bool Truncated);
}
