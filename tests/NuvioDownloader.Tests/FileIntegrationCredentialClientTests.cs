using System.Text.Json;
using Microsoft.Extensions.Options;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Library;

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
                ["AIOSTREAMS_USER_UUID"]);

            var path = Path.Combine(root, $"credentials-{requestId}.json");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            Assert.Equal("CredentialChange", document.RootElement.GetProperty("operation").GetString());
            Assert.Equal("sentinel-secret", document.RootElement.GetProperty("changes").GetProperty("NUVIO_PASSWORD").GetString());
            Assert.Equal("AIOSTREAMS_USER_UUID", document.RootElement.GetProperty("clear")[0].GetString());
            await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root, "nuvio.db"), Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly
            }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT StateJson FROM CacheGenerationState WHERE Id = 1;";
                var state = (string)(await command.ExecuteScalarAsync())!;
                using var generations = JsonDocument.Parse(state);
                Assert.NotEqual("profile-v1", generations.RootElement.GetProperty("ProfileGeneration").GetString());
                Assert.DoesNotContain("sentinel-secret", state);
            }
            Assert.False(File.Exists(Path.Combine(root, "cache-generations.json")));
            if (OperatingSystem.IsLinux())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SubmitAsync_ProfileSelectionFencesTheLibraryGeneration()
    {
        var root = CreateRoot();
        try
        {
            var client = CreateClient(root);
            var requestId = await client.SubmitAsync(
                new Dictionary<string, string> { ["NUVIO_PROFILE_ID"] = "3" }, []);

            var payload = await File.ReadAllTextAsync(Path.Combine(root, $"credentials-{requestId}.json"));
            Assert.Contains("\"NUVIO_PROFILE_ID\":\"3\"", payload, StringComparison.Ordinal);
            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root, "nuvio.db"), Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly
            }.ToString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT StateJson FROM CacheGenerationState WHERE Id = 1;";
            var state = (string)(await command.ExecuteScalarAsync())!;
            using var generations = JsonDocument.Parse(state);
            Assert.NotEqual("profile-v1", generations.RootElement.GetProperty("ProfileGeneration").GetString());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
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
            Assert.Single(Directory.EnumerateFiles(root));
            Assert.True(File.Exists(Path.Combine(root, "nuvio.db")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static FileIntegrationCredentialClient CreateClient(string inbox) =>
        new(Options.Create(new MaintenanceControlOptions { InboxPath = inbox }), new CacheGenerationStore(inbox, "profile-v1", "source-v1"));

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nuvio-credential-request-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }
}
