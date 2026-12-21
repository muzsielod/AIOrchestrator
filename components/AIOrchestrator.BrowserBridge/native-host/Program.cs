using System.Buffers.Binary;
using System.IO.Pipes;

namespace AIOrchestrator.BrowserBridge.NativeHost;

internal static class Program
{
    private const string PipeName = "AIOrchestrator.BrowserBridge";
    private const int MaximumMessageBytes = 1_048_576;

    public static async Task<int> Main()
    {
        if (!OperatingSystem.IsWindows())
            return 2;

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        try
        {
            await using var pipe = new NamedPipeClientStream(
                ".",
                PipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);
            await pipe.ConnectAsync(15_000, cancellation.Token);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
            var browserToDesktop = CopyFramesAsync(
                Console.OpenStandardInput(), pipe, linked.Token);
            var desktopToBrowser = CopyFramesAsync(
                pipe, Console.OpenStandardOutput(), linked.Token);

            var completed = await Task.WhenAny(browserToDesktop, desktopToBrowser);
            linked.Cancel();
            try { await completed; } catch (OperationCanceledException) { }
            try { await Task.WhenAll(browserToDesktop, desktopToBrowser); }
            catch (OperationCanceledException) { }

            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception exception)
        {
            await Console.Error.WriteLineAsync($"Browser Bridge native host: {exception.Message}");
            return 1;
        }
    }

    private static async Task CopyFramesAsync(
        Stream source,
        Stream destination,
        CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(int)];
        while (!cancellationToken.IsCancellationRequested)
        {
            await ReadExactlyOrEofAsync(source, header, cancellationToken);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is <= 0 or > MaximumMessageBytes)
                throw new InvalidDataException("Browser Bridge frame length is invalid.");

            var payload = new byte[length];
            await source.ReadExactlyAsync(payload, cancellationToken);

            // Validate JSON framing without interpreting or modifying user content.
            using (System.Text.Json.JsonDocument.Parse(payload)) { }

            await destination.WriteAsync(header, cancellationToken);
            await destination.WriteAsync(payload, cancellationToken);
            await destination.FlushAsync(cancellationToken);
        }
    }

    private static async Task ReadExactlyOrEofAsync(
        Stream stream,
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        var first = await stream.ReadAsync(buffer[..1], cancellationToken);
        if (first == 0)
            throw new EndOfStreamException("Browser Bridge channel closed.");

        await stream.ReadExactlyAsync(buffer[1..], cancellationToken);
    }
}
