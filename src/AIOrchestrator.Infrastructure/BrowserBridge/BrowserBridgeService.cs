using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace AIOrchestrator.Infrastructure.BrowserBridge;

public sealed record BrowserBridgeSettings(bool Enabled, string ExtensionId, bool AutomationPolicyAcknowledged);

/// <summary>
/// Optional, local-only transport to the Browser Bridge extension.
/// It never reads browser credentials or cookies and never performs automatic retries.
/// </summary>
public sealed class BrowserBridgeService : IAsyncDisposable
{
    public const string NativeHostName = "com.muzsielod.aiorchestrator_browser_bridge";
    public const string ExpectedExtensionId = "mefnkjjppelkhmcpopjpmimnijopgndc";
    public const string PipeName = "AIOrchestrator.BrowserBridge";


    private readonly string _rootDirectory;
    private readonly string _settingsPath;
    private readonly string _manifestPath;
    private readonly string _extensionDirectory;
    private readonly string _nativeHostExecutable;

    private BrowserBridgeSettings _settings = new(false, ExpectedExtensionId, false);
    private CancellationTokenSource? _serverCancellation;
    private Task? _serverTask;
    private NamedPipeServerStream? _activePipe;
    private volatile bool _connected;
    private string? _lastError;
    private bool _disposed;

    public BrowserBridgeService(string? applicationDirectory = null, string? dataDirectory = null)
    {
        var appDirectory = Path.GetFullPath(applicationDirectory ?? AppContext.BaseDirectory);
        _rootDirectory = Path.GetFullPath(dataDirectory ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AIOrchestrator", "BrowserBridge"));
        _settingsPath = Path.Combine(_rootDirectory, "settings.json");
        _manifestPath = Path.Combine(_rootDirectory, NativeHostName + ".json");
        _extensionDirectory = Path.Combine(appDirectory, "BrowserBridge", "Extension");
        _nativeHostExecutable = Path.Combine(appDirectory, "BrowserBridge", "NativeHost",
            "AIOrchestrator.BrowserBridge.NativeHost.exe");
    }

    public bool IsEnabled => _settings.Enabled && _settings.AutomationPolicyAcknowledged;
    public bool IsConnected => _connected;
    public string ExtensionDirectory => _extensionDirectory;
    public string StatusDescription => _lastError is not null
        ? "Browser Bridge needs attention: " + _lastError
        : !IsEnabled
            ? "Browser Bridge is disabled. Existing local and API providers are unaffected."
            : IsConnected
                ? "Local transport connected. No consumer web-chat provider adapter is enabled; no website messages can be sent."
                : "Enabled; waiting for you to open the extension popup and click Connect in Chrome or Edge.";

    public async Task<BrowserBridgeSettings> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await LoadSettingsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _lastError = "Settings could not be read: " + exception.Message;
            _settings = new BrowserBridgeSettings(false, ExpectedExtensionId, false);
        }
        return _settings;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await LoadSettingsAsync(cancellationToken).ConfigureAwait(false);
            if (!IsEnabled)
                return;

            ValidateExtensionId(_settings.ExtensionId);
            RegisterNativeHost(_settings.ExtensionId);
            StartPipeServer();
        }
        catch (Exception exception)
        {
            _lastError = exception.Message;
        }
    }

    public async Task ConfigureAsync(
        bool enabled,
        string? extensionId,
        bool automationPolicyAcknowledged,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var normalizedId = string.IsNullOrWhiteSpace(extensionId)
            ? ExpectedExtensionId
            : extensionId.Trim().ToLowerInvariant();

        if (enabled)
        {
            if (!automationPolicyAcknowledged)
                throw new UnauthorizedAccessException("Confirm that you understand Browser Bridge currently enables only the local transport; no website provider automation is enabled.");
            ValidateExtensionId(normalizedId);
            if (!File.Exists(_nativeHostExecutable))
                throw new FileNotFoundException(
                    "The Browser Bridge native host is not installed. Repair or reinstall AI Orchestrator.", _nativeHostExecutable);
            if (!File.Exists(Path.Combine(_extensionDirectory, "manifest.json")))
                throw new DirectoryNotFoundException(
                    "The Browser Bridge extension files are missing. Repair or reinstall AI Orchestrator.");

            RegisterNativeHost(normalizedId);
            _settings = new BrowserBridgeSettings(true, normalizedId, true);
            await SaveSettingsAsync(cancellationToken).ConfigureAwait(false);
            _lastError = null;
            StartPipeServer();
            return;
        }

        await StopPipeServerAsync().ConfigureAwait(false);
        UnregisterNativeHost();
        _settings = new BrowserBridgeSettings(false, normalizedId, false);
        await SaveSettingsAsync(cancellationToken).ConfigureAwait(false);
        _lastError = null;
    }

    private async Task LoadSettingsAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_settingsPath))
        {
            _settings = new BrowserBridgeSettings(false, ExpectedExtensionId, false);
            return;
        }

        await using var stream = new FileStream(_settingsPath, FileMode.Open, FileAccess.Read,
            FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var settings = await JsonSerializer.DeserializeAsync<BrowserBridgeSettings>(
            stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        _settings = settings is { Enabled: true, AutomationPolicyAcknowledged: true } && IsValidExtensionId(settings.ExtensionId)
            ? settings
            : new BrowserBridgeSettings(false, ExpectedExtensionId, false);
    }

    private async Task SaveSettingsAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_rootDirectory);
        var temporaryPath = _settingsPath + ".tmp";
        await using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write,
            FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            await JsonSerializer.SerializeAsync(stream, _settings,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        File.Move(temporaryPath, _settingsPath, overwrite: true);
    }

    private void RegisterNativeHost(string extensionId)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Native Messaging registration is supported only on Windows.");
        Directory.CreateDirectory(_rootDirectory);

        var manifest = new
        {
            name = NativeHostName,
            description = "Local AIOrchestrator Browser Bridge",
            path = _nativeHostExecutable,
            type = "stdio",
            allowed_origins = new[] { $"chrome-extension://{extensionId}/" }
        };
        File.WriteAllText(_manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions
        {
            WriteIndented = true
        }), new UTF8Encoding(false));

        RegisterBrowserHost(@"Software\Google\Chrome\NativeMessagingHosts\" + NativeHostName);
        RegisterBrowserHost(@"Software\Microsoft\Edge\NativeMessagingHosts\" + NativeHostName);
    }

    [SupportedOSPlatform("windows")]
    private void RegisterBrowserHost(string registryPath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(registryPath, writable: true)
            ?? throw new InvalidOperationException("Could not create the browser Native Messaging registration.");
        key.SetValue(string.Empty, _manifestPath, RegistryValueKind.String);
    }

    private void UnregisterNativeHost()
    {
        if (!OperatingSystem.IsWindows())
            return;
        foreach (var path in new[]
        {
            @"Software\Google\Chrome\NativeMessagingHosts\" + NativeHostName,
            @"Software\Microsoft\Edge\NativeMessagingHosts\" + NativeHostName
        })
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false); }
            catch (Exception exception) { _lastError = exception.Message; }
        }
    }

    private static void ValidateExtensionId(string extensionId)
    {
        if (!string.Equals(extensionId, ExpectedExtensionId, StringComparison.Ordinal))
            throw new ArgumentException(
                "The extension ID does not match the pinned AIOrchestrator Browser Bridge extension.",
                nameof(extensionId));
    }

    private static bool IsValidExtensionId(string? extensionId) =>
        string.Equals(extensionId, ExpectedExtensionId, StringComparison.Ordinal);

    private void StartPipeServer()
    {
        if (_serverTask is { IsCompleted: false })
            return;
        _serverCancellation?.Dispose();
        _serverCancellation = new CancellationTokenSource();
        var cancellationToken = _serverCancellation.Token;
        _serverTask = Task.Run(() => ListenForNativeHostAsync(cancellationToken));
    }

    private async Task ListenForNativeHostAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                    inBufferSize: 64 * 1024,
                    outBufferSize: 64 * 1024);

                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                _activePipe = pipe;
                try
                {
                    await ReadResponsesAsync(pipe, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    _connected = false;
                    _activePipe = null;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _lastError = exception.Message;
                try { await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            }
        }
    }

    private async Task ReadResponsesAsync(Stream pipe, CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(int)];
        var handshakeCompleted = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            await pipe.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is <= 0 or > 1_048_576)
                throw new InvalidDataException("The native host sent an invalid Browser Bridge frame length.");

            var payload = new byte[length];
            await pipe.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;

            if (!handshakeCompleted)
            {
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("type", out var type) ||
                    type.ValueKind != JsonValueKind.String ||
                    type.GetString() != "bridge.hello" ||
                    !root.TryGetProperty("protocolVersion", out var version) ||
                    version.ValueKind != JsonValueKind.Number ||
                    version.GetInt32() != 1 ||
                    !root.TryGetProperty("extensionId", out var extensionId) ||
                    extensionId.ValueKind != JsonValueKind.String ||
                    !string.Equals(extensionId.GetString(), ExpectedExtensionId, StringComparison.Ordinal))
                    throw new InvalidDataException("The connected browser extension identity or protocol version is invalid.");

                await WriteFrameAsync(pipe, new { type = "bridge.connected", protocolVersion = 1 },
                    cancellationToken).ConfigureAwait(false);
                handshakeCompleted = true;
                _connected = true;
                _lastError = null;
                continue;
            }

            throw new InvalidDataException("The browser extension sent an unexpected message; no provider adapter is enabled.");
        }
    }

    private static async Task WriteFrameAsync<T>(Stream stream, T message, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message);
        if (payload.Length is <= 0 or > 1_048_576)
            throw new InvalidDataException("The Browser Bridge handshake response exceeds the frame limit.");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task StopPipeServerAsync()
    {
        var cancellation = _serverCancellation;
        var task = _serverTask;
        _serverCancellation = null;
        _serverTask = null;
        cancellation?.Cancel();
        try { _activePipe?.Dispose(); } catch { }
        if (task is not null)
        {
            try { await task.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        cancellation?.Dispose();
        _connected = false;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopPipeServerAsync().ConfigureAwait(false);
    }
}

