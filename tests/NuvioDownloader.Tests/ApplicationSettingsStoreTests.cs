using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Settings;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Tests;

public sealed class ApplicationSettingsStoreTests
{
    [Fact]
    public async Task ReadAsync_UsesAutomaticUpdateOnByDefault()
    {
        var root = CreateRoot();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        try
        {
            var store = CreateStore(root, loggerFactory);
            var result = await store.ReadAsync();

            Assert.False(result.IsCorrupt);
            Assert.True(result.Settings.AutomaticUpdatesEnabled);
            Assert.Equal(UpdateCheckFrequency.FifteenMinutes, result.Settings.UpdateFrequency);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReadAsync_ImportsLegacyExplicitOptOut()
    {
        var root = CreateRoot();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        try
        {
            var store = CreateStore(root, loggerFactory);
            await File.WriteAllTextAsync(Path.Combine(root, "app-settings.json"),
                "{\"schemaVersion\":1,\"automaticUpdatesEnabled\":false,\"updateFrequency\":2}");
            var result = await store.ReadAsync();

            Assert.False(result.IsCorrupt);
            Assert.False(result.Settings.AutomaticUpdatesEnabled);
            Assert.Equal(UpdateCheckFrequency.EverySixHours, result.Settings.UpdateFrequency);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReadAsync_CorruptDataFailsClosedToUpdateOff()
    {
        var root = CreateRoot();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "app-settings.json"), "{broken");
            var result = await CreateStore(root, loggerFactory).ReadAsync();

            Assert.True(result.IsCorrupt);
            Assert.False(result.Settings.AutomaticUpdatesEnabled);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"schemaVersion\":2,\"automaticUpdatesEnabled\":true,\"updateFrequency\":0}")]
    [InlineData("{\"schemaVersion\":1}")]
    [InlineData("{\"schemaVersion\":1,\"automaticUpdatesEnabled\":false}")]
    public async Task ReadAsync_InvalidOrIncompleteSettingsFailClosedToUpdateOff(string json)
    {
        var root = CreateRoot();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "app-settings.json"), json);

            var result = await CreateStore(root, loggerFactory).ReadAsync();

            Assert.True(result.IsCorrupt);
            Assert.False(result.Settings.AutomaticUpdatesEnabled);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReadAsync_PreservesExplicitAutomaticUpdateOptOut()
    {
        var root = CreateRoot();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "app-settings.json"),
                "{\"schemaVersion\":1,\"automaticUpdatesEnabled\":false,\"updateFrequency\":0}");

            var result = await CreateStore(root, loggerFactory).ReadAsync();

            Assert.False(result.IsCorrupt);
            Assert.False(result.Settings.AutomaticUpdatesEnabled);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReadAsync_SettingsSymlinkFailsClosedToUpdateOff()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = CreateRoot();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        try
        {
            var outside = Path.Combine(root, "outside.json");
            await File.WriteAllTextAsync(outside,
                "{\"schemaVersion\":1,\"automaticUpdatesEnabled\":true,\"updateFrequency\":0}");
            var settingsPath = Path.Combine(root, "app-settings.json");
            File.CreateSymbolicLink(settingsPath, outside);

            var result = await CreateStore(root, loggerFactory).ReadAsync();

            Assert.True(result.IsCorrupt);
            Assert.False(result.Settings.AutomaticUpdatesEnabled);

            File.Delete(settingsPath);
            File.CreateSymbolicLink(settingsPath, Path.Combine(root, "missing.json"));
            result = await CreateStore(root, loggerFactory).ReadAsync();

            Assert.True(result.IsCorrupt);
            Assert.False(result.Settings.AutomaticUpdatesEnabled);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static LegacyApplicationSettingsImporter CreateStore(string root, ILoggerFactory loggerFactory) =>
        new(Options.Create(new MediaOptions { StateRoot = root }), loggerFactory.CreateLogger<LegacyApplicationSettingsImporter>());

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nuvio-app-settings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }
}
