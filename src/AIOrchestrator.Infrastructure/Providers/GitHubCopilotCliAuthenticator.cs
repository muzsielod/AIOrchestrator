using System.Diagnostics;
using System.Text.RegularExpressions;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Infrastructure.Providers;

/// <summary>
/// Delegates GitHub Copilot authentication to GitHub's official Copilot CLI.
/// The CLI owns its OAuth token and stores it in the OS credential manager.
/// This adapter never reads, copies, logs, or returns the token.
/// </summary>
public sealed class GitHubCopilotCliAuthenticator : IProviderAuthenticator
{
    public const string ExternalCredentialReference = "copilot-cli:default";
    public const string AuthenticationDocumentation =
        "https://docs.github.com/en/copilot/how-tos/copilot-cli/set-up-copilot-cli/authenticate-copilot-cli";

    private readonly string _cliExecutablePath;
    private readonly TimeProvider _timeProvider;

    public GitHubCopilotCliAuthenticator(string cliExecutablePath, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cliExecutablePath);
        if (!Path.IsPathFullyQualified(cliExecutablePath))
            throw new ArgumentException("Configure the absolute path to the official Copilot CLI executable.", nameof(cliExecutablePath));
        _cliExecutablePath = Path.GetFullPath(cliExecutablePath);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public static string? TryFindExecutable()
    {
        var candidates = new List<string>();
        var configured = Environment.GetEnvironmentVariable("COPILOT_CLI_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathFullyQualified(configured))
            candidates.Add(configured);

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            candidates.Add(Path.Combine(localAppData, "Programs", "GitHub Copilot CLI", "copilot.exe"));
            candidates.Add(Path.Combine(localAppData, "GitHub Copilot CLI", "copilot.exe"));
            candidates.Add(Path.Combine(localAppData, "Microsoft", "WinGet", "Links", "copilot.exe"));
        }
        if (!string.IsNullOrWhiteSpace(programFiles))
            candidates.Add(Path.Combine(programFiles, "GitHub Copilot CLI", "copilot.exe"));

        var pathValue = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathValue))
        {
            foreach (var directory in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try { candidates.Add(Path.Combine(directory.Trim('"'), "copilot.exe")); }
                catch (ArgumentException) { }
                catch (NotSupportedException) { }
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
                // Invalid PATH entries are ignored; discovery never launches or installs anything.
            }
        }
        return null;
    }

    public string ProviderId => "github-copilot";

    public IReadOnlyList<ProviderAuthOption> SupportedAuthentication { get; } =
    [
        new(ProviderAuthKind.OfficialCli, "GitHub Copilot CLI OAuth",
            true, AuthenticationDocumentation)
    ];

    public async Task<ProviderAuthenticationResult> AuthenticateAsync(
        ProviderAuthKind authenticationKind,
        IProgress<string>? userVisibleOutput,
        CancellationToken cancellationToken)
    {
        if (authenticationKind != ProviderAuthKind.OfficialCli)
            throw new NotSupportedException("GitHub Copilot supports the documented official CLI login flow in this adapter.");
        if (!File.Exists(_cliExecutablePath))
            throw new FileNotFoundException("The configured GitHub Copilot CLI executable was not found.", _cliExecutablePath);

        var startInfo = new ProcessStartInfo
        {
            FileName = _cliExecutablePath,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("login");
        startInfo.ArgumentList.Add("--web-flow");

        // Prevent an ambient token from silently overriding the account the user
        // explicitly authorizes in the browser.
        startInfo.Environment.Remove("COPILOT_GITHUB_TOKEN");
        startInfo.Environment.Remove("GH_TOKEN");
        startInfo.Environment.Remove("GITHUB_TOKEN");

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, args) => ReportSafe(args.Data, userVisibleOutput);
        process.ErrorDataReceived += (_, args) => ReportSafe(args.Data, userVisibleOutput);

        cancellationToken.ThrowIfCancellationRequested();
        if (!process.Start())
            throw new InvalidOperationException("GitHub Copilot CLI could not be started.");

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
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
            throw;
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"GitHub Copilot CLI authentication failed (exit code {process.ExitCode}).");

        return new ProviderAuthenticationResult(
            ProviderId,
            "GitHub Copilot CLI account",
            ProviderAuthKind.OfficialCli,
            ExternalCredentialReference,
            _timeProvider.GetUtcNow());
    }

    private static void ReportSafe(string? line, IProgress<string>? output)
    {
        if (string.IsNullOrWhiteSpace(line) || output is null)
            return;

        // Never forward token-shaped strings to the UI callback.
        var safe = Regex.Replace(line, @"(?i)\b(gho_|ghu_|ghp_|github_pat_)[A-Za-z0-9_]+\b", "[REDACTED]");
        if (safe.Length > 2048)
            safe = safe[..2048];
        try
        {
            output.Report(safe);
        }
        catch (Exception)
        {
            // A transient UI progress failure must not change provider authentication.
        }
    }
}
