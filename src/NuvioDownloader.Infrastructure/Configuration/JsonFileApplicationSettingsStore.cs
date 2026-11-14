using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Settings;

namespace NuvioDownloader.Infrastructure.Configuration;

public sealed class JsonFileApplicationSettingsStore(
    IOptions<MediaOptions> mediaOptions,
    ILogger<JsonFileApplicationSettingsStore> logger) : IApplicationSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string SettingsPath => Path.Combine(Path.GetFullPath(mediaOptions.Value.StateRoot), "app-settings.json");

    public async Task<ApplicationSettingsReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(SettingsPath))
            {
                return new ApplicationSettingsReadResult(new ApplicationSettings(), IsCorrupt: false);
            }

            await using var stream = File.OpenRead(SettingsPath);
            var settings = await JsonSerializer.DeserializeAsync<ApplicationSettings>(stream, JsonOptions, cancellationToken);
            if (settings is null || settings.SchemaVersion != 1 || !Enum.IsDefined(settings.UpdateFrequency))
            {
                return CorruptSettings();
            }

            return new ApplicationSettingsReadResult(settings, IsCorrupt: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning("Application settings could not be read; safe defaults are active.");
            return CorruptSettings();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(ApplicationSettings settings, CancellationToken cancellationToken = default)
    {
        if (settings.SchemaVersion != 1 || !Enum.IsDefined(settings.UpdateFrequency))
        {
            throw new ArgumentException("Application settings contain an unsupported value.", nameof(settings));
        }

        await _gate.WaitAsync(cancellationToken);
        var directory = Path.GetDirectoryName(SettingsPath)!;
        var temporaryPath = Path.Combine(directory, $".app-settings-{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                SetMode(temporaryPath);
                await JsonSerializer.SerializeAsync(stream, settings, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            File.Move(temporaryPath, SettingsPath, overwrite: true);
            SetMode(SettingsPath);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private ApplicationSettingsReadResult CorruptSettings() =>
        new(new ApplicationSettings(), IsCorrupt: true);

    private static void SetMode(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
