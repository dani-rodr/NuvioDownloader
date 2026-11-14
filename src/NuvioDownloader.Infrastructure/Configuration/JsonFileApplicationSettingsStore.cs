using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Settings;

namespace NuvioDownloader.Infrastructure.Configuration;

public sealed partial class JsonFileApplicationSettingsStore(
    IOptions<MediaOptions> mediaOptions,
    ILogger<JsonFileApplicationSettingsStore> logger) : IApplicationSettingsStore
{
    private const int MaximumSettingsBytes = 8192;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string SettingsPath => Path.Combine(Path.GetFullPath(mediaOptions.Value.StateRoot), "app-settings.json");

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
            if (settings is null || settings.SchemaVersion != 1 || !Enum.IsDefined(settings.UpdateFrequency) || settings.ProjectionRevision < 0)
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
        if (settings.SchemaVersion != 1 || !Enum.IsDefined(settings.UpdateFrequency) || settings.ProjectionRevision < 0)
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
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, SettingsPath, overwrite: true);
            if (OperatingSystem.IsLinux()) SettingsDirectoryDurability.Sync(directory);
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

    private static void SetMode(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    internal static partial class SettingsDirectoryDurability
    {
        private const int ReadOnly = 0;
        private const int CloseOnExec = 0x80000;
        private const int NoFollow = 0x20000;
        private const int Directory = 0x10000;

        public static void Sync(string path)
        {
            var descriptor = Open(path, ReadOnly | CloseOnExec | NoFollow | Directory, 0);
            if (descriptor < 0) throw new IOException("The settings directory could not be synchronized.");
            try
            {
                if (Fsync(descriptor) != 0) throw new IOException("The settings directory could not be synchronized.");
            }
            finally
            {
                _ = Close(descriptor);
            }
        }

        [System.Runtime.InteropServices.LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf8)]
        private static partial int Open(string path, int flags, uint mode);

        [System.Runtime.InteropServices.LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
        private static partial int Fsync(int descriptor);

        [System.Runtime.InteropServices.LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
        private static partial int Close(int descriptor);
    }
}
