using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AIOrchestrator.Infrastructure.Providers;

public sealed record CodexCliConnectionStatus(
    bool IsInstalled,
    bool IsConnectedWithChatGPT,
    bool ApiKeyLoginDetected,
    string Message);

public sealed record CodexCliOperationResult(
    bool Succeeded,
    string Message);

/// <summary>
/// Uses the official Codex CLI with its own isolated CODEX_HOME. Authentication is
/// performed by the CLI's ChatGPT OAuth flow; API-key environment variables are removed
/// from every child process, and the dedicated profile requires OS keyring storage.
/// Agent review runs use the CLI's read-only sandbox and never write project files.
/// </summary>
public sealed class CodexCliSpecialistService : IDisposable
{
    public const string InstallationDocumentation = "https://developers.openai.com/codex/cli";
    public const string ManageUsageUrl = "https://chatgpt.com/codex/settings/usage";

    private const int MaximumPromptCharacters = 32_000;
    private const int MaximumResponseCharacters = 48_000;
    private const int MaximumStdoutCharacters = 1_000_000;
    private const int MaximumStderrCharacters = 64_000;
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan LoginTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ReviewTimeout = TimeSpan.FromMinutes(5);

    private readonly string _codexHome;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;
    private int _sessionConsent;

    public CodexCliSpecialistService(string? codexHome = null)
    {
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData))
            throw new InvalidOperationException("Windows Local AppData is unavailable.");

        _codexHome = Path.GetFullPath(codexHome ??
            Path.Combine(localData, "AIOrchestrator", "CodexHome"));
    }

    public string CodexHome => _codexHome;

    public bool IsSessionConsentEnabled => Volatile.Read(ref _sessionConsent) == 1;

    public void SetSessionConsent(bool enabled) =>
        Volatile.Write(ref _sessionConsent, enabled ? 1 : 0);

    public static string? TryFindExecutable()
    {
        var candidates = new List<string>();
        var configured = Environment.GetEnvironmentVariable("CODEX_CLI_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathFullyQualified(configured))
            candidates.Add(configured);

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (var root in new[] { localAppData, programFiles }.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            candidates.Add(Path.Combine(root!, "Programs", "Codex", "codex.exe"));
            candidates.Add(Path.Combine(root!, "Codex", "codex.exe"));
            candidates.Add(Path.Combine(root!, "Programs", "OpenAI", "Codex", "codex.exe"));
        }

        var pathValue = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathValue))
        {
            foreach (var directory in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = directory.Trim('"');
                foreach (var name in new[] { "codex.exe", "codex.cmd", "codex.bat" })
                {
                    try { candidates.Add(Path.Combine(trimmed, name)); }
                    catch (ArgumentException) { }
                }
            }
        }

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var fullPath = Path.GetFullPath(candidate);
                if (File.Exists(fullPath))
                    return fullPath;
            }
            catch (Exception exception) when (
                exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
            {
                // Ignore malformed PATH entries; discovery never launches or installs software.
            }
        }

        return null;
    }

    public async Task<CodexCliConnectionStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var executable = TryFindExecutable();
            if (executable is null)
                return new(false, false, false,
                    "Codex CLI is not installed. Install the official Codex CLI, then refresh this connection.");

            try
            {
                EnsurePrivateProfile();
                var result = await RunCliAsync(
                    executable, ["login", "status"], null, StatusTimeout, null, cancellationToken)
                    .ConfigureAwait(false);
                var output = result.StandardOutput + Environment.NewLine + result.StandardError;
                var classification = ClassifyLoginStatus(result.ExitCode, output);
                return classification switch
                {
                    CodexLoginClassification.ChatGPT =>
                        new(true, true, false, "Connected with your ChatGPT account. Codex reviews use your ChatGPT plan allowance."),
                    CodexLoginClassification.ApiKey =>
                        new(true, false, true, "This Orchestrator Codex profile contains an API-key login. It is not used. Sign out here, then connect with ChatGPT."),
                    CodexLoginClassification.OtherCredential =>
                        new(true, false, false, "Codex is authenticated, but not with ChatGPT OAuth. AI Orchestrator only enables the ChatGPT-plan specialist."),
                    _ => new(true, false, false, "Codex is installed but not signed in with ChatGPT.")
                };
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return new(true, false, false,
                    "Could not verify Codex sign-in: " + SafeDiagnostic(exception.Message));
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CodexCliOperationResult> LoginAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var executable = TryFindExecutable();
        if (executable is null)
            return new(false, "Codex CLI is not installed. Install it from the official Codex CLI documentation first.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsurePrivateProfile();
            var status = await GetStatusCoreAsync(executable, cancellationToken).ConfigureAwait(false);
            if (status.IsConnectedWithChatGPT)
                return new(true, "Already connected using your ChatGPT account.");
            if (status.ApiKeyLoginDetected)
                return new(false,
                    "The isolated Orchestrator Codex profile contains an API-key login. Disconnect it first; the ChatGPT specialist never uses API-key authentication.");

            progress?.Report("Opening the official Codex ChatGPT sign-in flow…");
            var login = await RunCliAsync(
                executable, ["login"], null, LoginTimeout, progress, cancellationToken)
                .ConfigureAwait(false);
            if (login.ExitCode != 0)
                return new(false,
                    $"Codex sign-in did not complete (exit code {login.ExitCode}). " +
                    SafeDiagnostic(login.StandardError));

            var verified = await GetStatusCoreAsync(executable, cancellationToken).ConfigureAwait(false);
            return verified.IsConnectedWithChatGPT
                ? new(true, "Connected with ChatGPT. Codex can now be selected as an automatic read-only specialist.")
                : new(false, verified.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CodexCliOperationResult> LogoutAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var executable = TryFindExecutable();
        if (executable is null)
            return new(false, "Codex CLI is not installed.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsurePrivateProfile();
            var result = await RunCliAsync(
                executable, ["logout"], null, StatusTimeout, null, cancellationToken)
                .ConfigureAwait(false);
            if (result.ExitCode != 0)
                return new(false, "Codex sign-out failed: " + SafeDiagnostic(result.StandardError));
            return new(true, "The AI Orchestrator Codex profile was signed out. Other Codex profiles are untouched.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> ReviewAsync(
        string workingDirectory,
        string prompt,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        if (prompt.Length > MaximumPromptCharacters)
            throw new ArgumentOutOfRangeException(nameof(prompt),
                $"Codex review prompts are limited to {MaximumPromptCharacters:N0} characters.");

        var root = Path.GetFullPath(workingDirectory);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException("The selected read-only Codex review worktree does not exist.");

        var executable = TryFindExecutable()
            ?? throw new FileNotFoundException("Codex CLI is not installed. Connect it from Settings first.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? temporaryOutput = null;
        try
        {
            EnsurePrivateProfile();
            var status = await GetStatusCoreAsync(executable, cancellationToken).ConfigureAwait(false);
            if (!status.IsConnectedWithChatGPT)
                throw new UnauthorizedAccessException(status.Message);

            var runDirectory = Path.Combine(Path.GetTempPath(), "AIOrchestrator", "Codex", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(runDirectory);
            temporaryOutput = Path.Combine(runDirectory, "last-message.txt");

            progress?.Report("ChatGPT / Codex is reviewing the task in a read-only worktree…");
            var args = new[]
            {
                "exec", "--json", "--ephemeral",
                "--sandbox", "read-only",
                "--ask-for-approval", "never",
                "--output-last-message", temporaryOutput,
                "-"
            };
            var result = await RunCliAsync(
                executable, args, prompt, ReviewTimeout, progress, cancellationToken, root)
                .ConfigureAwait(false);

            if (result.ExitCode != 0)
                throw new InvalidOperationException(
                    $"Codex review failed (exit code {result.ExitCode}): {SafeDiagnostic(result.StandardError)}");

            string response;
            if (File.Exists(temporaryOutput))
            {
                var info = new FileInfo(temporaryOutput);
                if (info.Length > MaximumResponseCharacters * 4L)
                    throw new InvalidDataException("Codex returned an oversized review response.");
                response = await File.ReadAllTextAsync(temporaryOutput, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                response = ParseJsonlFinalMessage(result.StandardOutput);
            }

            response = response.Trim();
            if (string.IsNullOrWhiteSpace(response))
                throw new InvalidDataException("Codex completed without a final review message.");
            if (response.Length > MaximumResponseCharacters)
                response = response[..MaximumResponseCharacters] + Environment.NewLine + "[Codex review truncated]";
            return response;
        }
        finally
        {
            if (temporaryOutput is not null)
            {
                try
                {
                    var directory = Path.GetDirectoryName(temporaryOutput);
                    if (directory is not null && Directory.Exists(directory))
                        Directory.Delete(directory, recursive: true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            _gate.Release();
        }
    }

    public static CodexLoginClassification ClassifyLoginStatus(int exitCode, string output)
    {
        if (exitCode != 0)
            return CodexLoginClassification.NotLoggedIn;
        if (output.Contains("Logged in using ChatGPT", StringComparison.OrdinalIgnoreCase))
            return CodexLoginClassification.ChatGPT;
        if (output.Contains("API key configured", StringComparison.OrdinalIgnoreCase))
            return CodexLoginClassification.ApiKey;
        if (output.Contains("Logged in using access token", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Logged in using personal access token", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Logged in using workload identity", StringComparison.OrdinalIgnoreCase))
            return CodexLoginClassification.OtherCredential;
        return CodexLoginClassification.NotLoggedIn;
    }

    private async Task<CodexCliConnectionStatus> GetStatusCoreAsync(
        string executable, CancellationToken cancellationToken)
    {
        var result = await RunCliAsync(
            executable, ["login", "status"], null, StatusTimeout, null, cancellationToken)
            .ConfigureAwait(false);
        var classification = ClassifyLoginStatus(
            result.ExitCode, result.StandardOutput + Environment.NewLine + result.StandardError);
        return classification switch
        {
            CodexLoginClassification.ChatGPT =>
                new(true, true, false, "Connected with ChatGPT."),
            CodexLoginClassification.ApiKey =>
                new(true, false, true, "An API-key login is stored in the isolated Codex profile; API-key use is disabled."),
            CodexLoginClassification.OtherCredential =>
                new(true, false, false, "Codex is logged in with a non-ChatGPT credential. ChatGPT-plan use is not enabled."),
            _ => new(true, false, false, "Codex is not signed in with ChatGPT.")
        };
    }

    private void EnsurePrivateProfile()
    {
        Directory.CreateDirectory(_codexHome);
        var configPath = Path.Combine(_codexHome, "config.toml");
        const string requiredConfig = """
            cli_auth_credentials_store = "keyring"
            forced_login_method = "chatgpt"
            history.persistence = "none"

            [memories]
            use_memories = false
            generate_memories = false
            """;

        if (!File.Exists(configPath))
        {
            File.WriteAllText(configPath, requiredConfig + Environment.NewLine, new UTF8Encoding(false));
            return;
        }

        var existing = File.ReadAllText(configPath, Encoding.UTF8);
        if (!existing.Contains("cli_auth_credentials_store = \"keyring\"", StringComparison.Ordinal) ||
            !existing.Contains("forced_login_method = \"chatgpt\"", StringComparison.Ordinal) ||
            !existing.Contains("history.persistence = \"none\"", StringComparison.Ordinal) ||
            !existing.Contains("use_memories = false", StringComparison.Ordinal) ||
            !existing.Contains("generate_memories = false", StringComparison.Ordinal))
            throw new InvalidDataException(
                "The isolated Codex profile has been modified. Restore its ChatGPT-only login, keyring-only credentials, disabled history and disabled memory settings before using it.");
    }

    private async Task<CliProcessResult> RunCliAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string? standardInput,
        TimeSpan timeout,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        string? workingDirectory = null)
    {
        var startInfo = CreateStartInfo(executable, arguments);
        startInfo.WorkingDirectory = workingDirectory is null
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.GetFullPath(workingDirectory);
        startInfo.Environment["CODEX_HOME"] = _codexHome;
        foreach (var variable in new[]
        {
            "OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN",
            "OPENAI_BASE_URL", "OPENAI_ORG_ID", "OPENAI_PROJECT_ID"
        })
            startInfo.Environment.Remove(variable);

        cancellationToken.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!process.Start())
            throw new InvalidOperationException("Codex CLI could not be started.");

        var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaximumStdoutCharacters);
        var stderrTask = ReadBoundedAsync(process.StandardError, MaximumStderrCharacters);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        try
        {
            if (standardInput is not null)
            {
                await process.StandardInput.WriteAsync(standardInput.AsMemory(), timeoutSource.Token).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(timeoutSource.Token).ConfigureAwait(false);
            }
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
                throw;
            throw new TimeoutException("Codex exceeded its configured time limit.");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        if (stdout.Truncated || stderr.Truncated)
            throw new InvalidDataException("Codex returned more diagnostic output than AI Orchestrator allows.");

        if (progress is not null)
        {
            foreach (var line in stderr.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Take(20))
            {
                var safe = SafeDiagnostic(line);
                if (safe.Length > 0) progress.Report(safe);
            }
        }

        return new CliProcessResult(process.ExitCode, stdout.Text, stderr.Text);
    }

    private static ProcessStartInfo CreateStartInfo(string executable, IReadOnlyList<string> arguments)
    {
        var full = Path.GetFullPath(executable);
        var extension = Path.GetExtension(full);
        if (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
        {
            var commandInterpreter = Environment.GetEnvironmentVariable("ComSpec");
            if (string.IsNullOrWhiteSpace(commandInterpreter))
                commandInterpreter = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var command = QuoteCmdArgument(full) + " " +
                string.Join(" ", arguments.Select(QuoteCmdArgument));
            var shell = new ProcessStartInfo
            {
                FileName = commandInterpreter,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            shell.ArgumentList.Add("/d");
            shell.ArgumentList.Add("/s");
            shell.ArgumentList.Add("/c");
            shell.ArgumentList.Add("\"" + command + "\"");
            return shell;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = full,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    private static string QuoteCmdArgument(string value)
    {
        if (value.Contains('"') || value.Contains('\r') || value.Contains('\n') || value.Contains('\0'))
            throw new InvalidDataException("Codex CLI command arguments contain unsupported characters.");
        return "\"" + value.Replace("%", "%%", StringComparison.Ordinal) + "\"";
    }

    private static async Task<BoundedText> ReadBoundedAsync(StreamReader reader, int maximumCharacters)
    {
        var builder = new StringBuilder(Math.Min(maximumCharacters, 16 * 1024));
        var buffer = new char[8192];
        var truncated = false;
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), CancellationToken.None)
                    .ConfigureAwait(false);
                if (read == 0) break;
                var remaining = maximumCharacters - builder.Length;
                if (remaining > 0) builder.Append(buffer, 0, Math.Min(read, remaining));
                if (read > remaining) truncated = true;
            }
            return new BoundedText(builder.ToString(), truncated);
        }
        finally
        {
            Array.Clear(buffer);
        }
    }

    private static string ParseJsonlFinalMessage(string jsonl)
    {
        var result = new StringBuilder();
        foreach (var line in jsonl.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.TryGetProperty("item", out var item) &&
                    item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("type", out var itemType) &&
                    itemType.GetString() == "agent_message" &&
                    item.TryGetProperty("text", out var text) &&
                    text.ValueKind == JsonValueKind.String)
                    result.AppendLine(text.GetString());
            }
            catch (JsonException)
            {
                // Ignore diagnostic JSONL lines that do not match the final-message event.
            }
        }
        return result.ToString();
    }

    private static string SafeDiagnostic(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return string.Empty;
        var safe = System.Text.RegularExpressions.Regex.Replace(
            message,
            @"(?i)(sk-[A-Za-z0-9_-]{12,}|eyJ[A-Za-z0-9_-]{20,}|gh[pousr]_[A-Za-z0-9_]{20,})",
            "[REDACTED]");
        return safe.Length <= 800 ? safe : safe[..800] + " …";
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(CodexCliSpecialistService));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _gate.Wait();
        try { _disposed = true; }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    private sealed record BoundedText(string Text, bool Truncated);
    private sealed record CliProcessResult(int ExitCode, string StandardOutput, string StandardError);
}

public enum CodexLoginClassification
{
    NotLoggedIn,
    ChatGPT,
    ApiKey,
    OtherCredential
}
