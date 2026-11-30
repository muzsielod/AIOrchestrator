using System.Text;

namespace AIOrchestrator.Application.Execution;

/// <summary>Strict local text-file ingestion policy for the local-only chat surface.</summary>
public static class ChatAttachmentPolicy
{
    public const int MaximumFiles = 5;
    public const int MaximumFileBytes = 256 * 1024;
    public const int MaximumTotalBytes = 512 * 1024;

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".cs", ".json", ".xml", ".yaml", ".yml", ".toml", ".ini", ".log",
        ".py", ".js", ".ts", ".tsx", ".jsx", ".html", ".css", ".sql", ".ps1", ".sh", ".bat", ".cmd"
    };

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static async Task<IReadOnlyList<ChatFileAttachment>> ReadAsync(
        IReadOnlyList<string> filePaths, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        if (filePaths.Count is < 1 or > MaximumFiles)
            throw new ArgumentException("Select between one and five text files.", nameof(filePaths));

        var results = new List<ChatFileAttachment>(filePaths.Count);
        var totalBytes = 0;
        var seenPaths = new HashSet<string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var inputPath in filePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(inputPath))
                throw new ArgumentException("An attachment path is empty.", nameof(filePaths));
            var path = Path.GetFullPath(inputPath);
            if (!seenPaths.Add(path))
                throw new ArgumentException("The same file cannot be attached more than once.", nameof(filePaths));
            if (!AllowedExtensions.Contains(Path.GetExtension(path)))
                throw new InvalidDataException($"File type '{Path.GetExtension(path)}' is not allowed for chat attachments.");

            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) != 0 ||
                (attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Directories, symbolic links, and reparse points cannot be attached.");

            var info = new FileInfo(path);
            if (info.Length is <= 0 or > MaximumFileBytes)
                throw new InvalidDataException("Each attachment must contain 1 to 256 KiB of text.");
            totalBytes = checked(totalBytes + (int)info.Length);
            if (totalBytes > MaximumTotalBytes)
                throw new InvalidDataException("Combined attachment size cannot exceed 512 KiB.");

            var bytes = new byte[(int)info.Length];
            await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (stream.Length != info.Length)
                    throw new IOException("An attachment changed while it was being opened.");
                await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            }

            string text;
            try
            {
                text = StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw new InvalidDataException("Attachments must be valid UTF-8 text.");
            }
            finally
            {
                Array.Clear(bytes);
            }

            if (text.Contains('\\0'))
                throw new InvalidDataException("Binary content is not allowed in text attachments.");
            results.Add(new ChatFileAttachment(Path.GetFileName(path), text));
        }

        return results;
    }
}
