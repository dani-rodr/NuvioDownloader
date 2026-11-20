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
                restartAvailable = true,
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
            Assert.True(result.RestartAvailable);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReadStatusAsync_AllowsOlderStatusSoSettingsCanRequestFreshCheck()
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

            Assert.True(result.HelperAvailable);
            Assert.Equal("UpToDate", result.Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RequestCheckAsync_WritesOnlyVersionedCheckOnlyOperation()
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
            var path = Path.Combine(inbox, "update-operation.json");
            var content = await File.ReadAllTextAsync(path);

            Assert.Contains("\"action\":\"CheckOnly\"", content);
            Assert.Contains("\"createdAtUtc\"", content);
            Assert.Contains("\"targetDigest\":null", content);
            Assert.DoesNotContain("image", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("command", content, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RequestCheckAsync_ExplainsWhenAnotherRequestIsStillPending()
    {
        var root = CreateRoot();
        try
        {
            var inbox = Path.Combine(root, "inbox");
            Directory.CreateDirectory(inbox);
            await File.WriteAllTextAsync(Path.Combine(inbox, "update-operation.json"), "{}");

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateClient(root, inbox).RequestCheckAsync());

            Assert.Equal("An updater request is already pending.", exception.Message);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RequestUpdateNowAsync_QueuesVerifiedLatestCheckWithoutDigest()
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
            var requestId = await client.RequestUpdateNowAsync();
            var content = await File.ReadAllTextAsync(Path.Combine(inbox, "update-operation.json"));

            Assert.Contains("\"action\":\"UpdateNow\"", content);
            Assert.Contains("\"targetDigest\":null", content);
            Assert.Contains(requestId, content, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RequestRestartAsync_QueuesRestartOperationWithoutImageOrDigestControls()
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
                restartAvailable = true,
                status = "UpToDate",
                updatedAt = DateTimeOffset.UtcNow
            }));
            var client = CreateClient(root, inbox);

            var requestId = await client.RequestRestartAsync();
            var content = await File.ReadAllTextAsync(Path.Combine(inbox, "update-operation.json"));

            Assert.Contains("\"action\":\"RestartNow\"", content);
            Assert.Contains("\"targetDigest\":null", content);
            Assert.Contains(requestId, content, StringComparison.Ordinal);
            Assert.DoesNotContain("docker", content, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RequestRestartAsync_ExplainsMissingHostSupportWithoutSubmittingUnsupportedRequest()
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
                restartAvailable = false,
                status = "UpToDate",
                updatedAt = DateTimeOffset.UtcNow
            }));

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateClient(root, inbox).RequestRestartAsync());

            Assert.Contains("does not support safe restart yet", exception.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFiles(inbox));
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
