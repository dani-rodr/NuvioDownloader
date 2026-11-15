using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Settings;

namespace NuvioDownloader.Infrastructure.Configuration;

public sealed class LegacyApplicationSettingsImporter(
    IOptions<MediaOptions> mediaOptions,
    ILogger<LegacyApplicationSettingsImporter> logger)
{
    private const int MaximumSettingsBytes = 8192;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string SettingsPath => Path.Combine(Path.GetFullPath(mediaOptions.Value.StateRoot), "app-settings.json");

    public void DeleteLegacyFile()
    {
        try
        {
            var directory = new DirectoryInfo(Path.GetDirectoryName(SettingsPath)!);
            if (!directory.Exists || directory.LinkTarget is not null || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                return;
            var info = new FileInfo(SettingsPath);
            if (info.Exists && info.LinkTarget is null && (info.Attributes & FileAttributes.ReparsePoint) == 0)
                info.Delete();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public async Task<ApplicationSettingsReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var settingsDirectory = Path.GetDirectoryName(SettingsPath)!;
            if (new DirectoryInfo(settingsDirectory).LinkTarget is not null)
            {
                return CorruptSettings();
            }
            FileAttributes directoryAttributes;
            try
            {
                directoryAttributes = File.GetAttributes(settingsDirectory);
            }
            catch (DirectoryNotFoundException)
            {
                return new ApplicationSettingsReadResult(new ApplicationSettings(), IsCorrupt: false, IsMissing: true);
            }
            if ((directoryAttributes & FileAttributes.Directory) == 0
                || (directoryAttributes & FileAttributes.ReparsePoint) != 0)
            {
                return CorruptSettings();
            }

            if (new FileInfo(SettingsPath).LinkTarget is not null)
            {
                return CorruptSettings();
            }

            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(SettingsPath);
            }
            catch (FileNotFoundException)
            {
                return new ApplicationSettingsReadResult(new ApplicationSettings(), IsCorrupt: false, IsMissing: true);
            }
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0
                || new FileInfo(SettingsPath).Length is <= 0 or > MaximumSettingsBytes)
            {
                return CorruptSettings();
            }

            await using var stream = File.OpenRead(SettingsPath);
            if (stream.Length is <= 0 or > MaximumSettingsBytes)
            {
                return CorruptSettings();
            }
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (!HasRequiredProperties(document.RootElement))
            {
                return CorruptSettings();
            }

            var settings = document.RootElement.Deserialize<ApplicationSettings>(JsonOptions);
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

    private ApplicationSettingsReadResult CorruptSettings() =>
        new(new ApplicationSettings(AutomaticUpdatesEnabled: false), IsCorrupt: true);

    private static bool HasRequiredProperties(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var names = root.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.Contains("schemaVersion")
            && names.Contains("automaticUpdatesEnabled")
            && names.Contains("updateFrequency");
    }

}
