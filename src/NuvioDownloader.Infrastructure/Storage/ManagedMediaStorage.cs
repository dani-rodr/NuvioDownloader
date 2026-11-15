using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Core.Storage;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Infrastructure.Storage;

public sealed class ManagedMediaStorage(IOptions<MediaOptions> options, IMaintenanceGate maintenanceGate,
    SqliteManagedMovieRegistry registryStore) : IManagedMovieStorage
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, PendingDeletionPlan> _pendingDeletionPlans = new(StringComparer.Ordinal);

    private string MediaRoot => Path.GetFullPath(options.Value.MediaRoot);
    private string StagingRoot => Path.GetFullPath(options.Value.StagingRoot);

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

    public async Task SetAutoManageMissingPollsAsync(string contentId, int missingPolls, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(contentId) || missingPolls is < 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(missingPolls));
        EnsureStorageAvailable();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var files = await ReadRegistryAsync(cancellationToken);
            var index = files.FindIndex(file => file.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase));
            if (index < 0 || !files[index].IsAutomaticallyManaged) return;
            files[index] = files[index] with { AutoManageMissingPolls = missingPolls };
            await WriteRegistryAsync(files, cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public Task<MediaFileAvailability> GetMediaFileAvailabilityAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureMediaRootAvailable();
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath)) return Task.FromResult(MediaFileAvailability.Unknown);
        try
        {
            var fullPath = Path.GetFullPath(Path.Combine(MediaRoot, relativePath));
            EnsureWithinMediaRoot(fullPath);
            EnsureNoReparsePoints(fullPath);
            return Task.FromResult(File.Exists(fullPath) ? MediaFileAvailability.Present : MediaFileAvailability.Missing);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or InvalidOperationException)
        {
            return Task.FromResult(MediaFileAvailability.Unknown);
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
        CancellationToken cancellationToken = default) =>
        await PublishCoreAsync(movie, candidate, stagingPath, sizeBytes, automaticallyManaged: false, null, null, cancellationToken);

    public async Task<ManagedMovieFile> PublishWithProgressAsync(
        SavedMovie movie, DownloadCandidate candidate, string stagingPath, long sizeBytes,
        Action<long> copyProgress, Action finishing, CancellationToken cancellationToken = default) =>
        await PublishCoreAsync(movie, candidate, stagingPath, sizeBytes, automaticallyManaged: false,
            copyProgress, finishing, cancellationToken);

    public async Task<ManagedMovieFile> PublishAutomaticallyAsync(
        SavedMovie movie, DownloadCandidate candidate, string stagingPath, long sizeBytes,
        CancellationToken cancellationToken = default) =>
        await PublishCoreAsync(movie, candidate, stagingPath, sizeBytes, automaticallyManaged: true, null, null, cancellationToken);

    public async Task<ManagedMovieFile> PublishAutomaticallyWithProgressAsync(
        SavedMovie movie, DownloadCandidate candidate, string stagingPath, long sizeBytes,
        Action<long> copyProgress, Action finishing, CancellationToken cancellationToken = default) =>
        await PublishCoreAsync(movie, candidate, stagingPath, sizeBytes, automaticallyManaged: true,
            copyProgress, finishing, cancellationToken);

    private async Task<ManagedMovieFile> PublishCoreAsync(
        SavedMovie movie, DownloadCandidate candidate, string stagingPath, long sizeBytes,
        bool automaticallyManaged, Action<long>? copyProgress, Action? finishing,
        CancellationToken cancellationToken)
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
                    throw new IOException("The completed staging file size did not match the received transfer size.");
                }

                if (new DriveInfo(MediaRoot).AvailableFreeSpace - sizeBytes < options.Value.MinimumFreeSpaceBytes)
                {
                    throw new IOException("The media filesystem has insufficient free space to publish the completed download.");
                }

                await using (var source = new FileStream(fullStagingPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true))
                await using (var target = new FileStream(partialDestination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true))
                {
                    var buffer = new byte[1024 * 1024];
                    long copied = 0;
                    long nextProgress = 2 * 1024 * 1024;
                    while (true)
                    {
                        var read = await source.ReadAsync(buffer, cancellationToken);
                        if (read == 0) break;
                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        copied += read;
                        if (copied >= nextProgress || copied == sizeBytes)
                        {
                            copyProgress?.Invoke(copied);
                            nextProgress = copied + 2 * 1024 * 1024;
                        }
                    }
                    finishing?.Invoke();
                    await target.FlushAsync(cancellationToken);
                }

                if (new FileInfo(partialDestination).Length != sizeBytes)
                {
                    throw new IOException("The staged media copy did not match the received transfer size.");
                }

                File.Move(partialDestination, destination);
                var record = new ManagedMovieFile(
                    movie.ContentId,
                    movie.Title,
                    fileName,
                    destination,
                    sizeBytes,
                    DateTimeOffset.UtcNow,
                    File.GetLastWriteTimeUtc(destination), IsAutomaticallyManaged: automaticallyManaged,
                    NuvioAddedAt: automaticallyManaged ? movie.AddedAt : null);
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
        var plan = await PreviewManagedMovieDeletionAsync(contentId, cancellationToken);
        var result = await DeleteManagedMovieAsync(contentId, plan.Token, cancellationToken);
        if (!result.Succeeded) throw new InvalidOperationException(result.SafeError ?? "Managed movie deletion failed.");
    }

    public async Task<MovieDeletionPlan> PreviewManagedMovieDeletionAsync(string contentId, CancellationToken cancellationToken = default)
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
            var snapshot = BuildDeletionSnapshot(record, registry);
            ExpireDeletionPlans();
            var token = Guid.NewGuid().ToString("N");
            _pendingDeletionPlans[token] = snapshot;
            return new MovieDeletionPlan(token, snapshot.DeletesFolder,
                snapshot.Files.Select(file => Path.GetRelativePath(MediaRoot, file.Path)).Order(StringComparer.Ordinal).ToArray());
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<MovieDeletionResult> DeleteManagedMovieAsync(string contentId, string confirmationToken,
        CancellationToken cancellationToken = default)
    {
        using var operation = maintenanceGate.EnterOperation("managed movie deletion");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureMediaRootAvailable();
            EnsureStorageAvailable();
            if (!_pendingDeletionPlans.TryRemove(confirmationToken, out var confirmed))
                throw new InvalidOperationException("The deletion confirmation expired. Review the files and confirm again.");
            if (confirmed.CreatedAt < DateTimeOffset.UtcNow.AddMinutes(-5))
                throw new InvalidOperationException("The deletion confirmation expired. Review the files and confirm again.");
            var registry = await ReadRegistryAsync(cancellationToken);
            var record = registry.FirstOrDefault(item => string.Equals(item.ContentId, contentId, StringComparison.OrdinalIgnoreCase));
            if (record is null || !string.Equals(record.FullPath, confirmed.Record.FullPath, StringComparison.Ordinal))
                throw new InvalidOperationException("The managed movie changed after confirmation. Review it again before deleting.");
            var current = BuildDeletionSnapshot(record, registry);
            if (!SameSnapshot(confirmed, current))
                throw new InvalidOperationException("The movie files changed after confirmation. Review the deletion list and confirm again.");

            if (current.DeletesFolder)
            {
                ValidateNoReparseTree(current.FolderPath!);
                Directory.Delete(current.FolderPath!, recursive: true);
            }
            else
            {
                foreach (var file in current.Files)
                {
                    EnsureWithinMediaRoot(file.Path);
                    if (!File.Exists(file.Path))
                        throw new InvalidOperationException("A movie or associated file changed during deletion; refusing to continue.");
                    var actual = CaptureFile(file.Path);
                    if (actual != file)
                        throw new InvalidOperationException("A movie or associated file changed during deletion; refusing to continue.");
                    File.Delete(file.Path);
                }
            }

            registry.Remove(record);
            await WriteRegistryAsync(registry, cancellationToken);
            return new MovieDeletionResult(true,
                current.Files.Select(file => Path.GetRelativePath(MediaRoot, file.Path)).Order(StringComparer.Ordinal).ToArray(),
                current.DeletesFolder, null);
        }
        finally { _gate.Release(); }
    }

    private PendingDeletionPlan BuildDeletionSnapshot(ManagedMovieFile record, IReadOnlyList<ManagedMovieFile> registry)
    {
        var fullPath = Path.GetFullPath(record.FullPath);
        EnsureWithinMediaRoot(fullPath);
        EnsureNoReparsePoints(fullPath);
        if (!File.Exists(fullPath)) return new(record, [], false, null, DateTimeOffset.UtcNow);
        var info = new FileInfo(fullPath);
        if (info.Length != record.SizeBytes || info.LastWriteTimeUtc != record.LastWriteTimeUtc)
            throw new InvalidOperationException("The managed file changed since registration; refusing to delete it.");

        var directory = Path.GetDirectoryName(fullPath)!;
        if (!PathComparer.Equals(directory, Path.TrimEndingDirectorySeparator(MediaRoot)) && IsDedicatedMovieDirectory(directory, fullPath, registry))
        {
            ValidateNoReparseTree(directory);
            var folderFiles = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Select(CaptureFile).OrderBy(file => file.Path, PathComparer).ToArray();
            return new(record, folderFiles, true, directory, DateTimeOffset.UtcNow);
        }

        var files = Directory.EnumerateFiles(directory)
            .Where(path => PathComparer.Equals(Path.GetFullPath(path), fullPath)
                || IsAssociatedSidecar(Path.GetFileName(fullPath), Path.GetFileName(path)))
            .Select(path => { EnsureWithinMediaRoot(path); return CaptureFile(path); })
            .OrderBy(file => file.Path, PathComparer).ToArray();
        return new(record, files, false, null, DateTimeOffset.UtcNow);
    }

    private bool IsDedicatedMovieDirectory(string directory, string selectedFile, IReadOnlyList<ManagedMovieFile> registry)
    {
        try
        {
            if (Directory.EnumerateDirectories(directory).Any()) return false;
            var files = Directory.EnumerateFiles(directory).ToArray();
            if (!files.Any(path => PathComparer.Equals(Path.GetFullPath(path), selectedFile))
                || files.Count(path => VideoExtensions.Contains(Path.GetExtension(path))) != 1) return false;
            return !registry.Any(item => !PathComparer.Equals(Path.GetFullPath(item.FullPath), selectedFile)
                && Path.GetFullPath(item.FullPath).StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".webm", ".ts", ".m2ts" };
    private static readonly HashSet<string> SidecarExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".srt", ".ass", ".ssa", ".sub", ".idx", ".vtt", ".sup", ".nfo" };
    private static readonly HashSet<string> ArtworkExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp" };
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static bool IsAssociatedSidecar(string videoName, string candidateName)
    {
        var stem = Path.GetFileNameWithoutExtension(videoName);
        if (candidateName.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase)
            && SidecarExtensions.Contains(Path.GetExtension(candidateName))) return true;
        return ArtworkExtensions.Contains(Path.GetExtension(candidateName))
            && new[] { "-poster", "-thumb", "-fanart", "-banner" }.Any(suffix =>
                candidateName.Equals(stem + suffix + Path.GetExtension(candidateName), StringComparison.OrdinalIgnoreCase));
    }

    private static FileStamp CaptureFile(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("A movie or associated file is a symbolic link; refusing deletion.");
        var info = new FileInfo(path);
        return new(Path.GetFullPath(path), info.Length, info.LastWriteTimeUtc);
    }

    private static bool SameSnapshot(PendingDeletionPlan left, PendingDeletionPlan right) =>
        left.DeletesFolder == right.DeletesFolder && PathComparer.Equals(left.FolderPath, right.FolderPath)
        && left.Files.SequenceEqual(right.Files);

    private void ExpireDeletionPlans()
    {
        var expiry = DateTimeOffset.UtcNow.AddMinutes(-5);
        foreach (var (token, plan) in _pendingDeletionPlans)
            if (plan.CreatedAt < expiry) _pendingDeletionPlans.TryRemove(token, out _);
    }

    private static void ValidateNoReparseTree(string directory)
    {
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.TryPop(out var current))
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("The movie folder contains a symbolic link; refusing recursive deletion.");
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("The movie folder contains a symbolic link; refusing recursive deletion.");
                if (Directory.Exists(entry)) pending.Push(entry);
            }
        }
    }

    private sealed record FileStamp(string Path, long Length, DateTime LastWriteTimeUtc);
    private sealed record PendingDeletionPlan(ManagedMovieFile Record, FileStamp[] Files, bool DeletesFolder, string? FolderPath, DateTimeOffset CreatedAt);

    private async Task<List<ManagedMovieFile>> ReadRegistryAsync(CancellationToken cancellationToken) =>
        (await registryStore.ReadAsync(cancellationToken)).ToList();

    private Task WriteRegistryAsync(List<ManagedMovieFile> records, CancellationToken cancellationToken) =>
        registryStore.WriteAsync(records, cancellationToken);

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
            if (ExistsIncludingDanglingLinks(current)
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

    private static bool ExistsIncludingDanglingLinks(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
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
