using System.Text.Json;
using Microsoft.Extensions.Options;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Tests;

public sealed class FileIntegrationCredentialClientTests
{
    [Fact]
    public async Task SubmitAsync_WritesAllowlistedWriteOnlyRequestWithRestrictedPermissions()
    {
        var root = CreateRoot();
        try
        {
            var client = CreateClient(root);
            var requestId = await client.SubmitAsync(
                new Dictionary<string, string> { ["NUVIO_PASSWORD"] = "sentinel-secret" },
                ["JELLYFIN_API_KEY"]);

            var path = Path.Combine(root, $"credentials-{requestId}.json");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            Assert.Equal("CredentialChange", document.RootElement.GetProperty("operation").GetString());
            Assert.Equal("sentinel-secret", document.RootElement.GetProperty("changes").GetProperty("NUVIO_PASSWORD").GetString());
            Assert.Equal("JELLYFIN_API_KEY", document.RootElement.GetProperty("clear")[0].GetString());
            if (OperatingSystem.IsLinux())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("ADMIN_PASSWORD", "must-not-be-allowed")]
    [InlineData("NUVIO_PASSWORD", "")]
    public async Task SubmitAsync_RejectsUnsupportedOrBlankValues(string key, string value)
    {
        var root = CreateRoot();
        try
        {
            var client = CreateClient(root);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.SubmitAsync(new Dictionary<string, string> { [key] = value }, []));
            Assert.Empty(Directory.EnumerateFiles(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static FileIntegrationCredentialClient CreateClient(string inbox) =>
        new(Options.Create(new MaintenanceControlOptions { InboxPath = inbox }));

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nuvio-credential-request-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }
}
