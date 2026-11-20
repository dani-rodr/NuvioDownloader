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
            var eventLog = new SqliteApplicationEventLog(root, loggerFactory.CreateLogger<SqliteApplicationEventLog>());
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
    public async Task ReadRecentAsync_ClampsRequestedCountAndReturnsChronologicalOrder()
    {
        var root = CreateRoot();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        try
        {
            var eventLog = new SqliteApplicationEventLog(root, loggerFactory.CreateLogger<SqliteApplicationEventLog>());
            await eventLog.WriteAsync("Information", "test.one", "One");
            await eventLog.WriteAsync("Information", "test.two", "Two");

            var result = await eventLog.ReadRecentAsync(int.MaxValue);

            Assert.Equal(2, result.Count);
            Assert.Equal("test.one", result[0].Code);
            Assert.Equal("test.two", result[1].Code);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReadAfterAsync_ReturnsOnlyEventsAfterTheCursorInIdOrder()
    {
        var root = CreateRoot();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        try
        {
            var eventLog = new SqliteApplicationEventLog(root, loggerFactory.CreateLogger<SqliteApplicationEventLog>());
            await eventLog.WriteAsync("Information", "test.one", "One");
            await eventLog.WriteAsync("Information", "test.two", "Two");
            await eventLog.WriteAsync("Information", "test.three", "Three");

            var initial = await eventLog.ReadRecentAsync(3);
            var result = await eventLog.ReadAfterAsync(initial[0].Id, 10);

            Assert.Equal(["test.two", "test.three"], result.Select(entry => entry.Code));
            Assert.True(result[0].Id < result[1].Id);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ClearAsync_RemovesRetainedEventsAndNewWritesRemainReadableWithIncreasingIds()
    {
        var root = CreateRoot();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        try
        {
            var eventLog = new SqliteApplicationEventLog(root, loggerFactory.CreateLogger<SqliteApplicationEventLog>());
            await eventLog.WriteAsync("Information", "test.before", "Before clear");
            var before = Assert.Single(await eventLog.ReadRecentAsync());

            Assert.Equal(1, await eventLog.ClearAsync());
            Assert.Empty(await eventLog.ReadRecentAsync());

            await eventLog.WriteAsync("Information", "test.after", "After clear");
            var after = Assert.Single(await eventLog.ReadRecentAsync());
            Assert.Equal("test.after", after.Code);
            Assert.True(after.Id > before.Id);
            Assert.Equal("test.after", Assert.Single(await eventLog.ReadAfterAsync(before.Id)).Code);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ReadRecentAsync_ImportsAllLegacyLogsOnceAndRemovesFiles()
    {
        var root = CreateRoot();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        try
        {
            var legacyDirectory = Path.Combine(root, "logs");
            Directory.CreateDirectory(legacyDirectory);
            var legacyFiles = new List<string>();
            for (var index = 0; index < 6; index++)
            {
                var legacyFile = Path.Combine(legacyDirectory, $"events{index}.jsonl");
                legacyFiles.Add(legacyFile);
                await File.WriteAllTextAsync(legacyFile,
                    $"{{\"timestamp\":\"2026-11-14T00:00:0{index}+00:00\",\"severity\":\"Information\",\"code\":\"legacy.event.{index}\",\"message\":\"password=old-secret\"}}\n");
            }
            var eventLog = new SqliteApplicationEventLog(root, loggerFactory.CreateLogger<SqliteApplicationEventLog>());

            var entries = await eventLog.ReadRecentAsync();

            Assert.Equal(6, entries.Count);
            Assert.All(entries, entry => Assert.Equal("password=[redacted]", entry.Message));
            Assert.All(legacyFiles, path => Assert.False(File.Exists(path)));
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
