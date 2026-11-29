using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using AIOrchestrator.Core.Execution;

namespace AIOrchestrator.Infrastructure.Security;

/// <summary>
/// Windows DPAPI CurrentUser-protected checkpoint files. Only opaque GUID references
/// are persisted in SQLite; checkpoint bytes are never written to disk in plaintext.
/// </summary>
public sealed class WindowsDpapiTaskCheckpointStore : ITaskCheckpointStore
{
    private const uint UiForbidden = 0x1;
    private const int MaximumCheckpointBytes = 10 * 1024 * 1024;
    private const int MaximumCiphertextBytes = MaximumCheckpointBytes + 4096;
    private readonly string _directory;

    public WindowsDpapiTaskCheckpointStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
    }

    public async Task<string> SaveAsync(ReadOnlyMemory<byte> checkpoint, CancellationToken cancellationToken)
    {
        EnsureWindows();
        cancellationToken.ThrowIfCancellationRequested();
        if (checkpoint.IsEmpty)
            throw new ArgumentException("Checkpoint content cannot be empty.", nameof(checkpoint));
        if (checkpoint.Length > MaximumCheckpointBytes)
            throw new ArgumentOutOfRangeException(nameof(checkpoint), "Checkpoint exceeds the 10 MiB limit.");

        var plaintext = checkpoint.ToArray();
        byte[]? protectedBytes = null;
        var reference = Guid.NewGuid().ToString("N");
        var destination = GetPath(reference);
        var temporary = Path.Combine(_directory, $".{reference}.{Guid.NewGuid():N}.tmp");

        try
        {
            Directory.CreateDirectory(_directory);
            protectedBytes = Protect(plaintext);
            if (protectedBytes.Length > MaximumCiphertextBytes)
                throw new InvalidDataException("Protected checkpoint exceeds the storage limit.");

            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(protectedBytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: false);
            return reference;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (protectedBytes is not null)
                CryptographicOperations.ZeroMemory(protectedBytes);
            try
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            catch (IOException)
            {
                // Best-effort cleanup; the temporary file contains DPAPI ciphertext only.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort cleanup; do not mask the original operation result.
            }
        }
    }

    public async Task<byte[]?> LoadAsync(string referenceId, CancellationToken cancellationToken)
    {
        EnsureWindows();
        cancellationToken.ThrowIfCancellationRequested();
        var path = GetPath(referenceId);
        if (!File.Exists(path))
            return null;

        byte[]? protectedBytes = null;
        try
        {
            await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (stream.Length <= 0 || stream.Length > MaximumCiphertextBytes)
                    throw new InvalidDataException("Protected checkpoint has an invalid size.");
                protectedBytes = new byte[checked((int)stream.Length)];
                await stream.ReadExactlyAsync(protectedBytes, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return Unprotect(protectedBytes);
        }
        finally
        {
            if (protectedBytes is not null)
                CryptographicOperations.ZeroMemory(protectedBytes);
        }
    }

    public Task DeleteAsync(string referenceId, CancellationToken cancellationToken)
    {
        EnsureWindows();
        cancellationToken.ThrowIfCancellationRequested();
        var path = GetPath(referenceId);
        if (File.Exists(path))
            File.Delete(path);
        return Task.CompletedTask;
    }

    private string GetPath(string referenceId)
    {
        if (!Guid.TryParseExact(referenceId, "N", out var id))
            throw new ArgumentException("Checkpoint reference is invalid.", nameof(referenceId));
        return Path.Combine(_directory, id.ToString("N") + ".dpapi");
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("DPAPI checkpoint protection is available only on Windows.");
    }

    private static byte[] Protect(byte[] plaintext)
    {
        var input = AllocateBlob(plaintext);
        DataBlob output = default;
        try
        {
            if (!CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                UiForbidden, out output))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not protect task checkpoint with DPAPI.");
            return CopyAndClear(output, MaximumCiphertextBytes);
        }
        finally
        {
            FreeAndClear(input);
            FreeAndClear(output);
        }
    }

    private static byte[] Unprotect(byte[] protectedBytes)
    {
        var input = AllocateBlob(protectedBytes);
        DataBlob output = default;
        IntPtr description = IntPtr.Zero;
        try
        {
            if (!CryptUnprotectData(ref input, out description, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                UiForbidden, out output))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not unprotect task checkpoint with DPAPI.");
            return CopyAndClear(output, MaximumCheckpointBytes);
        }
        finally
        {
            FreeAndClear(input);
            FreeAndClear(output);
            if (description != IntPtr.Zero)
                _ = LocalFree(description);
        }
    }

    private static DataBlob AllocateBlob(byte[] bytes)
    {
        var pointer = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, pointer, bytes.Length);
        return new DataBlob { Size = bytes.Length, Data = pointer };
    }

    private static byte[] CopyAndClear(DataBlob blob, int maximumSize)
    {
        if (blob.Size < 0 || blob.Size > maximumSize || (blob.Size > 0 && blob.Data == IntPtr.Zero))
            throw new InvalidDataException("DPAPI returned an invalid checkpoint size.");
        var result = new byte[blob.Size];
        if (result.Length > 0)
            Marshal.Copy(blob.Data, result, 0, result.Length);
        return result;
    }

    private static void FreeAndClear(DataBlob blob)
    {
        if (blob.Data == IntPtr.Zero)
            return;
        if (blob.Size > 0 && blob.Size <= MaximumCiphertextBytes)
        {
            for (var index = 0; index < blob.Size; index++)
                Marshal.WriteByte(blob.Data, index, 0);
        }
        _ = LocalFree(blob.Data);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn, string? description, IntPtr optionalEntropy, IntPtr reserved,
        IntPtr prompt, uint flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn, out IntPtr description, IntPtr optionalEntropy, IntPtr reserved,
        IntPtr prompt, uint flags, out DataBlob dataOut);

    [DllImport("kernel32.dll", SetLastError = false)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
