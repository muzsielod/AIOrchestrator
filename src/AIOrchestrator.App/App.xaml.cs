using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml;

namespace AIOrchestrator.App;

public partial class App : Microsoft.UI.Xaml.Application
{
    private Window? _window;

    public App()
    {
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        UnhandledException += OnWinUiUnhandledException;

        StartupDiagnostics.Write("App constructor entered.");
        try
        {
            InitializeComponent();
            StartupDiagnostics.Write("Application XAML initialized.");
        }
        catch (Exception exception)
        {
            StartupDiagnostics.WriteException("Application XAML initialization failed.", exception);
            ShowStartupError(exception);
            throw;
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        StartupDiagnostics.Write("OnLaunched entered.");
        try
        {
            _window = new MainWindow();
            StartupDiagnostics.Write("MainWindow constructed.");
            _window.Activate();
            StartupDiagnostics.Write("Window activated.");
        }
        catch (Exception exception)
        {
            StartupDiagnostics.WriteException("Window launch failed.", exception);
            ShowStartupError(exception);
        }
    }

    private static void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs args)
    {
        var detail = args.ExceptionObject?.ToString() ?? "No exception details were supplied.";
        StartupDiagnostics.Write($"Unhandled AppDomain exception (terminating={args.IsTerminating}): {detail}");
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs args) =>
        StartupDiagnostics.WriteException("Unobserved task exception.", args.Exception);

    private static void OnWinUiUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs args) =>
        StartupDiagnostics.WriteException("Unhandled WinUI exception.", args.Exception);

    private static void ShowStartupError(Exception exception)
    {
        var message = "AI Orchestrator could not open its main window.\n\n" +
            exception.Message + "\n\nStartup details were written to:\n" +
            StartupDiagnostics.LogPath;
        try
        {
            NativeMethods.MessageBox(
                IntPtr.Zero,
                message,
                "AI Orchestrator startup failure",
                NativeMethods.MbOk | NativeMethods.MbIconError | NativeMethods.MbTopmost);
        }
        catch
        {
            // The diagnostic file remains available when a native message box cannot be shown.
        }
    }
}

internal static class StartupDiagnostics
{
    private const string LogPathEnvironmentVariable = "AIORCHESTRATOR_STARTUP_LOG";
    private static readonly object Sync = new();
    private static readonly Encoding Utf8WithoutBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static string LogPath
    {
        get
        {
            var overridePath = Environment.GetEnvironmentVariable(LogPathEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(overridePath))
                return overridePath;

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var baseDirectory = string.IsNullOrWhiteSpace(localAppData)
                ? Path.GetTempPath()
                : localAppData;
            return Path.Combine(baseDirectory, "AIOrchestrator", "Logs", "startup.log");
        }
    }

    public static void Write(string message)
    {
        var line = $"{DateTimeOffset.UtcNow:O} | {message}{Environment.NewLine}";
        lock (Sync)
        {
            try
            {
                Append(LogPath, line);
            }
            catch
            {
                try
                {
                    Append(Path.Combine(Path.GetTempPath(), "AIOrchestrator", "startup-fallback.log"), line);
                }
                catch
                {
                    // Startup logging must never prevent the application from launching.
                }
            }
        }
    }

    public static void WriteException(string context, Exception exception)
    {
        var details = new StringBuilder()
            .AppendLine(context)
            .AppendLine(exception.ToString());

        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            details.Append("Exception HRESULT: 0x")
                .AppendLine(current.HResult.ToString("X8"));

            foreach (var property in current.GetType().GetProperties(
                         BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (!property.Name.Contains("Line", StringComparison.OrdinalIgnoreCase) &&
                    !property.Name.Contains("Position", StringComparison.OrdinalIgnoreCase) &&
                    !property.Name.Contains("BaseUri", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    var value = property.GetValue(current);
                    if (value is not null)
                        details.Append(property.Name).Append(": ").AppendLine(value.ToString());
                }
                catch
                {
                    // Diagnostic reflection must not interfere with startup.
                }
            }

            foreach (System.Collections.DictionaryEntry item in current.Data)
                details.Append("Exception.Data[").Append(item.Key).Append("] = ")
                    .AppendLine(item.Value?.ToString());
        }

        Write(details.ToString());
    }

    private static void Append(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);
        File.AppendAllText(path, content, Utf8WithoutBom);
    }
}

internal static class NativeMethods
{
    public const uint MbOk = 0x00000000;
    public const uint MbIconError = 0x00000010;
    public const uint MbTopmost = 0x00040000;

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    public static extern int MessageBox(IntPtr windowHandle, string text, string caption, uint type);
}
