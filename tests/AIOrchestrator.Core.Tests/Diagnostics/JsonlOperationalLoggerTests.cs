using AIOrchestrator.Core.Diagnostics;
using AIOrchestrator.Infrastructure.Diagnostics;
using Xunit;

namespace AIOrchestrator.Core.Tests.Diagnostics;

public sealed class JsonlOperationalLoggerTests
{
    [Fact]
    public async Task WritesOnlyClosedAllowlistedStructuredFields()
    {
        var directory = NewDirectory();
        try
        {
            await using var logger = new JsonlOperationalLogger(directory);
            await logger.WriteAsync(new OperationalLogEvent(
                Guid.NewGuid(), OperationalEventCode.LocalTaskFailed,
                OperationalOutcome.Failed, 123, OperationalFailureCode.UnexpectedFailure));

            var content = await File.ReadAllTextAsync(Path.Combine(directory, "operational.jsonl"));
            Assert.Contains("\"EventCode\":\"LocalTaskFailed\"", content);
            Assert.Contains("\"FailureCode\":\"UnexpectedFailure\"", content);
            Assert.DoesNotContain("prompt", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("token", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("message", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("exception", content, StringComparison.OrdinalIgnoreCase);
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public async Task RejectsInvalidCodesAndFailureMetadataOnSuccessfulEvents()
    {
        var directory = NewDirectory();
        try
        {
            await using var logger = new JsonlOperationalLogger(directory);
            await Assert.ThrowsAsync<ArgumentException>(() => logger.WriteAsync(
                new OperationalLogEvent(Guid.NewGuid(), (OperationalEventCode)999, OperationalOutcome.Started)));
            await Assert.ThrowsAsync<ArgumentException>(() => logger.WriteAsync(
                new OperationalLogEvent(Guid.NewGuid(), OperationalEventCode.LocalTaskCompleted,
                    OperationalOutcome.Succeeded, FailureCode: OperationalFailureCode.UnexpectedFailure)));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => logger.WriteAsync(
                new OperationalLogEvent(Guid.NewGuid(), OperationalEventCode.LocalTaskCompleted,
                    OperationalOutcome.Succeeded, DurationMilliseconds: -1)));
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public async Task RotatesFilesAndBoundsRetainedHistory()
    {
        var directory = NewDirectory();
        try
        {
            await using var logger = new JsonlOperationalLogger(directory, maximumFileBytes: 256, retainedFiles: 2);
            for (var index = 0; index < 12; index++)
                await logger.WriteAsync(new OperationalLogEvent(
                    Guid.NewGuid(), OperationalEventCode.LocalTaskCompleted,
                    OperationalOutcome.Succeeded, 1));

            Assert.True(File.Exists(Path.Combine(directory, "operational.jsonl")));
            Assert.True(File.Exists(Path.Combine(directory, "operational.1.jsonl")));
            Assert.True(File.Exists(Path.Combine(directory, "operational.2.jsonl")));
            Assert.False(File.Exists(Path.Combine(directory, "operational.3.jsonl")));
            Assert.Equal(3, Directory.GetFiles(directory, "operational*.jsonl").Length);
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public async Task ConcurrentWritesProduceCompleteJsonLines()
    {
        var directory = NewDirectory();
        try
        {
            await using var logger = new JsonlOperationalLogger(directory);
            await Task.WhenAll(Enumerable.Range(0, 40).Select(index => logger.WriteAsync(
                new OperationalLogEvent(Guid.NewGuid(), OperationalEventCode.LocalTaskCompleted,
                    OperationalOutcome.Succeeded, index))));
            var lines = await File.ReadAllLinesAsync(Path.Combine(directory, "operational.jsonl"));
            Assert.Equal(40, lines.Length);
            foreach (var line in lines)
                Assert.Equal("LocalTaskCompleted", System.Text.Json.JsonDocument.Parse(line)
                    .RootElement.GetProperty("EventCode").GetString());
        }
        finally { DeleteDirectory(directory); }
    }

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "AIOrchestratorLoggingTests", Guid.NewGuid().ToString("N"));

    private static void DeleteDirectory(string directory)
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }
}
