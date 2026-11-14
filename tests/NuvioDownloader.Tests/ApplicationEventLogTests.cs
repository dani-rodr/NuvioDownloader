using Microsoft.Extensions.Logging;
using NuvioDownloader.Infrastructure.Logging;

namespace NuvioDownloader.Tests;

public sealed class ApplicationEventLogTests
{
    [Fact]
    public async Task WriteAsync_RedactsSecretsAndReadRecentIsBounded()
    {
        var root = CreateRoot();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        try
        {
            var eventLog = new JsonlApplicationEventLog(root, loggerFactory.CreateLogger<JsonlApplicationEventLog>());
            await eventLog.WriteAsync(
                "Information",
                "test.event",
                "Request failed at https://example.test/path?token=secret-value password=plain-secret Bearer abc.def.ghi",
                movieTitle: "Sample");

            var result = await eventLog.ReadRecentAsync(1);

            var entry = Assert.Single(result);
            Assert.Contains("[redacted-url]", entry.Message);
            Assert.Contains("password=[redacted]", entry.Message);
            Assert.Contains("Bearer [redacted]", entry.Message);
            Assert.DoesNotContain("secret-value", entry.Message);
            Assert.DoesNotContain("plain-secret", entry.Message);
            Assert.DoesNotContain("abc.def.ghi", entry.Message);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReadRecentAsync_SkipsMalformedLinesAndClampsRequestedCount()
    {
        var root = CreateRoot();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        try
        {
            var eventLog = new JsonlApplicationEventLog(root, loggerFactory.CreateLogger<JsonlApplicationEventLog>());
            await eventLog.WriteAsync("Information", "test.one", "One");
            await File.AppendAllTextAsync(Path.Combine(root, "logs", "events.jsonl"), "{broken}\n");
            await eventLog.WriteAsync("Information", "test.two", "Two");

            var result = await eventLog.ReadRecentAsync(int.MaxValue);

            Assert.Equal(2, result.Count);
            Assert.Equal("test.two", result[0].Code);
            Assert.Equal("test.one", result[1].Code);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nuvio-event-log-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }
}
