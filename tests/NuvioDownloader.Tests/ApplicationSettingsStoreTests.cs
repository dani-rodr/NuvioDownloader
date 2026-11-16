using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Tests;

public sealed class ApplicationSettingsStoreTests
{
    [Fact]
    public async Task ReadAsync_ImportsSettingsWithoutUpdaterPreferences()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nuvio-settings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        using var loggerFactory = LoggerFactory.Create(_ => { });
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "app-settings.json"),
                "{\"schemaVersion\":1,\"automaticUpdatesEnabled\":true,\"updateFrequency\":2}");
            var importer = new LegacyApplicationSettingsImporter(
                Options.Create(new MediaOptions { StateRoot = root }),
                loggerFactory.CreateLogger<LegacyApplicationSettingsImporter>());

            var result = await importer.ReadAsync();

            Assert.False(result.IsCorrupt);
            Assert.False(result.Settings.AutoManageSavedMovies);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReadAsync_CorruptLegacyJsonFailsClosed()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nuvio-settings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        using var loggerFactory = LoggerFactory.Create(_ => { });
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "app-settings.json"), "{broken");
            var importer = new LegacyApplicationSettingsImporter(
                Options.Create(new MediaOptions { StateRoot = root }),
                loggerFactory.CreateLogger<LegacyApplicationSettingsImporter>());

            var result = await importer.ReadAsync();

            Assert.True(result.IsCorrupt);
            Assert.False(result.Settings.AutoManageSavedMovies);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
