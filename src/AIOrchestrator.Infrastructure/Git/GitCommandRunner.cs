using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace AIOrchestrator.Infrastructure.Git;

public sealed record GitCommandResult(int ExitCode, string StandardOutput, string StandardError);

public interface IGitCommandRunner
{
    Task<GitCommandResult> RunAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        string? accessToken,
        TimeSpan timeout,
        CancellationToken cancellationToken);
}

/// <summary>
/// Runs Git without a shell, disables ambient credential helpers and prompts, and
/// supplies a GitHub App token only as an in-memory HTTP Authorization header.
/// </summary>
public sealed class GitCommandRunner : IGitCommandRunner
{
    private const int MaximumOutputCharacters = 1024 * 1024;
    private readonly string? _configuredExecutablePath;

    public GitCommandRunner(string? executablePath = null)
    {
        _configuredExecutablePath = string.IsNullOrWhiteSpace(executablePath)
            ? null
            : Path.GetFullPath(executablePath);
    }

    public async Task<GitCommandResult> RunAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        string? accessToken,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Count == 0 || arguments.Any(argument =>
                argument is null || argument.Length > 4096 || argument.Contains('\0')))
            throw new ArgumentException("Git arguments are invalid.", nameof(arguments));
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromHours(2))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        if (!Directory.Exists(workingDirectory))
            throw new DirectoryNotFoundException("The Git working directory does not exist.");
        if (accessToken is not null &&
            (accessToken.Length is < 8 or > 4096 || accessToken.Any(char.IsWhiteSpace)))
            throw new ArgumentException("The GitHub access token is invalid.", nameof(accessToken));

        cancellationToken.ThrowIfCancellationRequested();
        var executable = ResolveGitExecutable();
        var temporaryDirectory = Path.Combine(
            Path.GetTempPath(), "AIOrchestrator", "Git", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryDirectory);
        var emptyGlobalConfig = Path.Combine(temporaryDirectory, "empty.config");
        var emptyHooksDirectory = Path.Combine(temporaryDirectory, "hooks");
        string? authorizationHeader = null;
        byte[]? credentialBytes = null;

        try
        {
            await File.WriteAllTextAsync(emptyGlobalConfig, string.Empty, new UTF8Encoding(false), cancellationToken)
                .ConfigureAwait(false);
            Directory.CreateDirectory(emptyHooksDirectory);

            if (accessToken is not null)
            {
                credentialBytes = Encoding.UTF8.GetBytes("x-access-token:" + accessToken);
                authorizationHeader = "AUTHORIZATION: basic " + Convert.ToBase64String(credentialBytes);
                CryptographicOperations.ZeroMemory(credentialBytes);
                credentialBytes = null;
            }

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
            foreach (var argument in arguments)
                startInfo.ArgumentList.Add(argument);

            // Remove inherited Git settings that could redirect the operation, re-enable
            // prompting, or cause HTTP headers to be written to diagnostic traces.
            foreach (var variable in new[]
            {
                "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY",
                "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_COMMON_DIR", "GIT_NAMESPACE",
                "GIT_CEILING_DIRECTORIES", "GIT_DISCOVERY_ACROSS_FILESYSTEM", "GIT_SHALLOW_FILE",
                "GIT_INDEX_VERSION", "GIT_REPLACE_REF_BASE", "GIT_TEMPLATE_DIR", "GIT_CONFIG_PARAMETERS",
                "GIT_CONFIG_SYSTEM", "GIT_TRACE", "GIT_TRACE_PACKET", "GIT_TRACE_CURL",
                "GIT_TRACE_CURL_NO_DATA", "GIT_TRACE2", "GIT_TRACE2_EVENT", "GIT_TRACE2_PERF",
                "GIT_TRACE_SETUP", "GIT_TRACE_SHALLOW", "GIT_TRACE_REFS", "GIT_TRACE_PACK_ACCESS",
                "GIT_TRACE_PACKFILE", "GIT_TRACE_FETCH", "GIT_TRACE_REDACT",
                "GIT_CURL_VERBOSE", "GIT_ASKPASS", "SSH_ASKPASS", "GIT_SSL_NO_VERIFY"
            })
                startInfo.Environment.Remove(variable);

            startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
            startInfo.Environment["GCM_INTERACTIVE"] = "Never";
            startInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            startInfo.Environment["GIT_ATTR_NOSYSTEM"] = "1";
            startInfo.Environment["GIT_CONFIG_GLOBAL"] = emptyGlobalConfig;
            startInfo.Environment["GIT_CONFIG_COUNT"] = authorizationHeader is null ? "2" : "3";
            startInfo.Environment["GIT_CONFIG_KEY_0"] = "credential.helper";
            startInfo.Environment["GIT_CONFIG_VALUE_0"] = string.Empty;
            startInfo.Environment["GIT_CONFIG_KEY_1"] = "core.hooksPath";
            startInfo.Environment["GIT_CONFIG_VALUE_1"] = emptyHooksDirectory;
            if (authorizationHeader is not null)
            {
                startInfo.Environment["GIT_CONFIG_KEY_2"] = "http.https://github.com/.extraheader";
                startInfo.Environment["GIT_CONFIG_VALUE_2"] = authorizationHeader;
            }

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
                throw new InvalidOperationException("Git could not be started.");
            startInfo.Environment.Remove("GIT_CONFIG_VALUE_2");

            var standardOutputTask = ReadBoundedAsync(process.StandardOutput);
            var standardErrorTask = ReadBoundedAsync(process.StandardError);
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);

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
                await Task.WhenAll(standardOutputTask, standardErrorTask).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                    throw;
                throw new TimeoutException("The Git operation exceeded its time limit.");
            }

            var standardOutputResult = await standardOutputTask.ConfigureAwait(false);
            var standardErrorResult = await standardErrorTask.ConfigureAwait(false);
            if (standardOutputResult.Truncated || standardErrorResult.Truncated)
                throw new InvalidDataException("Git returned more diagnostic output than the application allows.");
            var standardOutput = standardOutputResult.Text;
            var standardError = standardErrorResult.Text;

            if (accessToken is not null)
            {
                standardOutput = standardOutput.Replace(accessToken, "[REDACTED]", StringComparison.Ordinal);
                standardError = standardError.Replace(accessToken, "[REDACTED]", StringComparison.Ordinal);
            }
            if (authorizationHeader is not null)
            {
                standardOutput = standardOutput.Replace(authorizationHeader, "[REDACTED]", StringComparison.Ordinal);
                standardError = standardError.Replace(authorizationHeader, "[REDACTED]", StringComparison.Ordinal);
            }

            return new GitCommandResult(process.ExitCode, standardOutput, standardError);
        }
        finally
        {
            if (credentialBytes is not null)
                CryptographicOperations.ZeroMemory(credentialBytes);
            try
            {
                if (Directory.Exists(temporaryDirectory))
                    Directory.Delete(temporaryDirectory, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<BoundedProcessOutput> ReadBoundedAsync(StreamReader reader)
    {
        var builder = new StringBuilder(Math.Min(MaximumOutputCharacters, 16 * 1024));
        var buffer = new char[8192];
        var truncated = false;
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), CancellationToken.None)
                    .ConfigureAwait(false);
                if (read == 0) break;

                var remaining = MaximumOutputCharacters - builder.Length;
                if (remaining > 0)
                    builder.Append(buffer, 0, Math.Min(read, remaining));
                if (read > remaining)
                    truncated = true;
                // Continue draining after the cap so Git cannot block on a full pipe.
            }

            return new BoundedProcessOutput(builder.ToString(), truncated);
        }
        finally
        {
            Array.Clear(buffer);
        }
    }

    private sealed record BoundedProcessOutput(string Text, bool Truncated);

    private string ResolveGitExecutable()
    {
        if (_configuredExecutablePath is not null)
        {
            if (File.Exists(_configuredExecutablePath))
                return _configuredExecutablePath;
            throw new FileNotFoundException("The configured Git executable was not found.", _configuredExecutablePath);
        }

        var executableName = OperatingSystem.IsWindows() ? "git.exe" : "git";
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
            foreach (var programFiles in new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            }.Where(value => !string.IsNullOrWhiteSpace(value)))
            {
                var candidate = Path.Combine(programFiles, "Git", "cmd", "git.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        throw new FileNotFoundException(
            OperatingSystem.IsWindows()
                ? "Git for Windows was not found. Install Git for Windows, then restart AI Orchestrator."
                : "Git was not found on PATH. Install Git, then restart AI Orchestrator.");
    }
}
