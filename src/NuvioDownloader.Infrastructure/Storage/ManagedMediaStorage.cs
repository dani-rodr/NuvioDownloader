using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Core.Storage;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Infrastructure.Storage;

public sealed class ManagedMediaStorage(IOptions<MediaOptions> options, IMaintenanceGate maintenanceGate) : IManagedMovieStorage
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string MediaRoot => Path.GetFullPath(options.Value.MediaRoot);
    private string StateRoot => Path.GetFullPath(options.Value.StateRoot);
    private string StagingRoot => Path.GetFullPath(options.Value.StagingRoot);
    private string RegistryPath => Path.Combine(StateRoot, "managed-movies.json");

    public async Task<StorageSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        EnsureMediaRootAvailable();
        EnsureStorageAvailable();
        if (!options.Value.RequireStorageMarkers)
        {
            Directory.CreateDirectory(StagingRoot);
        }
        var files = await GetManagedMoviesAsync(cancellationToken);
        var mediaDrive = new DriveInfo(MediaRoot);
        var stagingDrive = new DriveInfo(StagingRoot);
        return new StorageSnapshot(
            MediaRoot,
            mediaDrive.TotalSize,
            mediaDrive.AvailableFreeSpace,
            files.Sum(file => file.SizeBytes),
            files.Count,
            stagingDrive.TotalSize,
            stagingDrive.AvailableFreeSpace,
            string.Equals(mediaDrive.Name, stagingDrive.Name, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
    }

    public async Task<IReadOnlyList<ManagedMovieFile>> GetManagedMoviesAsync(CancellationToken cancellationToken = default)
    {
        EnsureStorageAvailable();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var files = await ReadRegistryAsync(cancellationToken);
            return files.Select(file => file with { IsPresent = File.Exists(file.FullPath) }).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public string CreateStagingPath(string contentId)
    {
        EnsureStorageAvailable();
        if (!options.Value.RequireStorageMarkers)
        {
            Directory.CreateDirectory(StagingRoot);
        }
        return Path.Combine(StagingRoot, $"{Sanitize(contentId)}-{Guid.NewGuid():N}.partial");
    }

    public async Task<ManagedMovieFile> PublishAsync(
        SavedMovie movie,
        DownloadCandidate candidate,
        string stagingPath,
        long sizeBytes,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureMediaRootAvailable();
            EnsureStorageAvailable();
            var fullStagingPath = Path.GetFullPath(stagingPath);
            var stagingPrefix = StagingRoot.EndsWith(Path.DirectorySeparatorChar) ? StagingRoot : StagingRoot + Path.DirectorySeparatorChar;
            if (!fullStagingPath.StartsWith(stagingPrefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Refusing to publish a staging file outside the configured staging directory.");
            }

            if (!File.Exists(fullStagingPath) || (File.GetAttributes(fullStagingPath) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException("The staging file is missing or is a symbolic link.");
            }

            var registry = await ReadRegistryAsync(cancellationToken);
            if (registry.Any(item => string.Equals(item.ContentId, movie.ContentId, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("This movie is already registered as a managed local file.");
            }

            var extension = SafeExtension(candidate.FileName)
                            ?? throw new InvalidOperationException("The source filename has no supported video extension.");
            var year = ExtractYear(movie.ReleaseInfo);
            var stem = year is null ? movie.Title : $"{movie.Title} ({year})";
            var fileName = $"{Sanitize(stem)} [{Sanitize(movie.ContentId)}]{extension}";
            var destination = Path.GetFullPath(Path.Combine(MediaRoot, fileName));
            EnsureWithinMediaRoot(destination);
            if (File.Exists(destination))
            {
                throw new IOException("A file with the destination name already exists; it will not be overwritten.");
            }

            var partialDestination = destination + $".{Guid.NewGuid():N}.partial";
            try
            {
                var stagingInfo = new FileInfo(fullStagingPath);
                if (!stagingInfo.Exists || stagingInfo.Length != sizeBytes)
                {
                    throw new IOException("The completed staging file size did not match the validated download size.");
                }

                if (new DriveInfo(MediaRoot).AvailableFreeSpace - sizeBytes < options.Value.MinimumFreeSpaceBytes)
                {
                    throw new IOException("The media filesystem has insufficient free space to publish the completed download.");
                }

                await using (var source = new FileStream(fullStagingPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true))
                await using (var target = new FileStream(partialDestination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true))
                {
                    await source.CopyToAsync(target, cancellationToken);
                    await target.FlushAsync(cancellationToken);
                }

                if (new FileInfo(partialDestination).Length != sizeBytes)
                {
                    throw new IOException("The staged media copy did not match the validated download size.");
                }

                File.Move(partialDestination, destination);
                var record = new ManagedMovieFile(
                    movie.ContentId,
                    movie.Title,
                    fileName,
                    destination,
                    sizeBytes,
                    DateTimeOffset.UtcNow,
                    File.GetLastWriteTimeUtc(destination));
                registry.Add(record);
                try
                {
                    await WriteRegistryAsync(registry, cancellationToken);
                }
                catch
                {
                    File.Delete(destination);
                    throw;
                }

                return record;
            }
            finally
            {
                if (File.Exists(partialDestination))
                {
                    File.Delete(partialDestination);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteManagedMovieAsync(string contentId, CancellationToken cancellationToken = default)
    {
        using var operation = maintenanceGate.EnterOperation("managed movie deletion");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureMediaRootAvailable();
            EnsureStorageAvailable();
            var registry = await ReadRegistryAsync(cancellationToken);
            var record = registry.FirstOrDefault(item => string.Equals(item.ContentId, contentId, StringComparison.OrdinalIgnoreCase));
            if (record is null)
            {
                throw new InvalidOperationException("This movie is not registered as managed by NuvioDownloader.");
            }

            var fullPath = Path.GetFullPath(record.FullPath);
            EnsureWithinMediaRoot(fullPath);
            if (File.Exists(fullPath))
            {
                var info = new FileInfo(fullPath);
                EnsureNoReparsePoints(fullPath);
                if (info.Length != record.SizeBytes || info.LastWriteTimeUtc != record.LastWriteTimeUtc)
                {
                    throw new InvalidOperationException("The managed file changed since registration; refusing to delete it.");
                }
                File.Delete(fullPath);
            }

            registry.Remove(record);
            await WriteRegistryAsync(registry, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<ManagedMovieFile>> ReadRegistryAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(RegistryPath))
        {
            return [];
        }

        await using var stream = File.OpenRead(RegistryPath);
        return await JsonSerializer.DeserializeAsync<List<ManagedMovieFile>>(stream, JsonOptions, cancellationToken)
               ?? throw new InvalidDataException("The managed movie registry is invalid; refusing to modify files.");
    }

    private async Task WriteRegistryAsync(List<ManagedMovieFile> records, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(StateRoot);
        var temp = RegistryPath + ".tmp";
        await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 16 * 1024, useAsync: true))
        {
            await JsonSerializer.SerializeAsync(stream, records, JsonOptions, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        File.Move(temp, RegistryPath, overwrite: true);
    }

    private void EnsureWithinMediaRoot(string path)
    {
        var prefix = MediaRoot.EndsWith(Path.DirectorySeparatorChar) ? MediaRoot : MediaRoot + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            || Directory.Exists(path))
        {
            throw new InvalidOperationException("Refusing to modify a path outside the configured media root.");
        }

        EnsureNoReparsePoints(path);
    }

    private void EnsureNoReparsePoints(string path)
    {
        var current = Path.GetFullPath(path);
        while (current.StartsWith(MediaRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            if ((File.Exists(current) || Directory.Exists(current))
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException("Refusing to modify a symbolic link or reparse point in the managed media path.");
            }

            if (string.Equals(current, MediaRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                break;
            }

            var parent = Path.GetDirectoryName(current);
            if (parent is null)
            {
                break;
            }
            current = parent;
        }
    }

    private void EnsureMediaRootAvailable()
    {
        EnsureStorageAvailable();
        if (Path.GetFullPath(MediaRoot) == Path.GetPathRoot(MediaRoot))
        {
            throw new InvalidOperationException("MEDIA_ROOT must be a dedicated movie directory, not a filesystem root.");
        }

        if (Directory.Exists(MediaRoot))
        {
            return;
        }

        if (options.Value.RequireStorageMarkers || Path.IsPathRooted(options.Value.MediaRoot))
        {
            throw new DirectoryNotFoundException("The configured absolute MEDIA_ROOT does not exist. Refusing to create a fallback directory.");
        }

        Directory.CreateDirectory(MediaRoot);
    }

    private void EnsureStorageAvailable()
    {
        if (!options.Value.RequireStorageMarkers)
        {
            return;
        }

        var storageId = options.Value.StorageId;
        if (string.IsNullOrWhiteSpace(storageId)
            || !HasExpectedMarker(MediaRoot, storageId)
            || !HasExpectedMarker(StagingRoot, storageId))
        {
            throw new StorageUnavailableException("Configured media storage is unavailable or does not match the expected storage.");
        }
    }

    private static bool HasExpectedMarker(string root, string expectedStorageId)
    {
        try
        {
            if (!Directory.Exists(root)
                || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            var markerPath = Path.Combine(root, ".nuvio-storage-id");
            if (!File.Exists(markerPath) || (File.GetAttributes(markerPath) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            return string.Equals(File.ReadAllText(markerPath).Trim(), expectedStorageId, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? SafeExtension(string? sourceFileName)
    {
        var extension = Path.GetExtension(sourceFileName ?? string.Empty).ToLowerInvariant();
        return extension is ".mkv" or ".mp4" or ".m4v" or ".avi" or ".mov" or ".wmv" or ".webm" or ".ts" or ".m2ts"
            ? extension
            : null;
    }

    private static string? ExtractYear(string? releaseInfo)
    {
        var match = Regex.Match(releaseInfo ?? string.Empty, @"(?<!\d)(?<year>19\d{2}|20\d{2})(?!\d)");
        return match.Success ? match.Groups["year"].Value : null;
    }

    private static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat("<>:\"/\\|?*".ToCharArray()).ToHashSet();
        var cleaned = new string(value.Select(character => invalid.Contains(character) || char.IsControl(character) ? '_' : character).ToArray());
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "movie" : cleaned;
    }
}
