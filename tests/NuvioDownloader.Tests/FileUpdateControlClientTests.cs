using System.Text.Json;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Settings;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Tests;

public sealed class FileUpdateControlClientTests
{
    [Fact]
    public async Task ReadStatusAsync_RequiresFreshKnownSafeStatus()
    {
        var root = CreateRoot();
        try
        {
            var client = CreateClient(root);
            var statusPath = Path.Combine(root, "status.json");
            await File.WriteAllTextAsync(statusPath, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                helperAvailable = true,
                status = "UpdateAvailable",
                message = "password=do-not-expose",
                updatedAt = DateTimeOffset.UtcNow,
                lastCheckAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                availableDigest = "sha256:" + new string('a', 64)
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            var result = await client.ReadStatusAsync();

            Assert.True(result.HelperAvailable);
            Assert.Equal("A newer image is available.", result.Message);
            Assert.DoesNotContain("do-not-expose", result.Message);
            Assert.NotNull(result.AvailableDigest);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReadStatusAsync_FailsClosedForStaleStatus()
    {
        var root = CreateRoot();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "status.json"), JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                helperAvailable = true,
                status = "UpToDate",
                updatedAt = DateTimeOffset.UtcNow.AddHours(-1)
            }));

            var result = await CreateClient(root).ReadStatusAsync();

            Assert.False(result.HelperAvailable);
            Assert.Equal("NotInstalled", result.Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RequestCheckAsync_WritesOnlyFixedManualCheckMessage()
    {
        var root = CreateRoot();
        try
        {
            var inbox = Path.Combine(root, "inbox");
            Directory.CreateDirectory(inbox);
            await File.WriteAllTextAsync(Path.Combine(root, "status.json"), JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                helperAvailable = true,
                status = "UpToDate",
                updatedAt = DateTimeOffset.UtcNow
            }));

            var client = CreateClient(root, inbox);
            var requestId = await client.RequestCheckAsync();
            var path = Path.Combine(inbox, $"check-{requestId}.json");
            var content = await File.ReadAllTextAsync(path);

            Assert.Contains("\"action\":\"Check\"", content);
            Assert.DoesNotContain("image", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("command", content, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static FileUpdateControlClient CreateClient(string root, string? inbox = null) =>
        new(Options.Create(new MaintenanceControlOptions
        {
            StatusPath = Path.Combine(root, "status.json"),
            InboxPath = inbox ?? Path.Combine(root, "missing-inbox")
        }));

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nuvio-update-control-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }
}
