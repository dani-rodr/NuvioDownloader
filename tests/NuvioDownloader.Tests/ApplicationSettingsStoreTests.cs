using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Settings;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Tests;

public sealed class ApplicationSettingsStoreTests
{
    [Fact]
    public async Task ReadAsync_UsesAutomaticUpdateOffByDefault()
    {
        var root = CreateRoot();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        try
        {
            var store = CreateStore(root, loggerFactory);
            var result = await store.ReadAsync();

            Assert.False(result.IsCorrupt);
            Assert.False(result.Settings.AutomaticUpdatesEnabled);
            Assert.Equal(UpdateCheckFrequency.FifteenMinutes, result.Settings.UpdateFrequency);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAndReadAsync_PersistsVersionedSettings()
    {
        var root = CreateRoot();
        using var loggerFactory = LoggerFactory.Create(_ => { });
        try
        {
            var store = CreateStore(root, loggerFactory);
            var settings = new ApplicationSettings(1, true, UpdateCheckFrequency.EverySixHours);

            await store.SaveAsync(settings);
            var result = await store.ReadAsync();

            Assert.False(result.IsCorrupt);
            Assert.Equal(settings, result.Settings);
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

    private static JsonFileApplicationSettingsStore CreateStore(string root, ILoggerFactory loggerFactory) =>
        new(Options.Create(new MediaOptions { StateRoot = root }), loggerFactory.CreateLogger<JsonFileApplicationSettingsStore>());

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nuvio-app-settings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }
}
