using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Library;

namespace NuvioDownloader.Infrastructure.Storage;

public sealed class SqliteManagedMovieRegistry(IDbContextFactory<LibraryDbContext> contexts, IOptions<MediaOptions> options)
{
    private const int MaximumProjectionBytes = 16 * 1024 * 1024;
    private const int MaximumRecords = 20_000;
    private const string Component = "managed-movies";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string StateRoot => Path.GetFullPath(options.Value.StateRoot);
    private string MediaRoot => Path.GetFullPath(options.Value.MediaRoot);
    private string ProjectionPath => Path.Combine(StateRoot, "managed-movies.json");

    public async Task<IReadOnlyList<ManagedMovieFile>> ReadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var rows = await db.ManagedMovieRegistry.AsNoTracking().OrderBy(row => row.SortOrder).ToArrayAsync(cancellationToken);
            var marker = await db.LegacyStateImports.AsNoTracking().SingleOrDefaultAsync(row => row.Component == Component, cancellationToken);
            var projection = await ReadProjectionAsync(cancellationToken);

            if (!projection.Exists)
            {
                if (rows.Length == 0 && marker is null) return [];
                if (marker is null || marker.ImportedRecords != rows.Length)
                    throw new InvalidDataException("Managed-file registry recovery state is ambiguous; refusing to assume the registry is empty.");
                var current = rows.Select(ToMovie).ToArray();
                await WriteAsyncCoreAsync(db, current, cancellationToken);
                return current;
            }

            if (projection.Invalid)
            {
                if (marker is null || marker.ImportedRecords != rows.Length)
                    throw new InvalidDataException("The managed-file registry is corrupt and recovery state is ambiguous; refusing to assume the registry is empty.");
                var current = rows.Select(ToMovie).ToArray();
                await WriteAsyncCoreAsync(db, current, cancellationToken);
                return current;
            }

            var digest = Convert.ToHexStringLower(SHA256.HashData(projection.Bytes!));
            var projectedRecords = projection.Records!;
            var matchesDatabase = marker is not null
                && string.Equals(marker.SourceSha256, digest, StringComparison.Ordinal)
                && marker.ImportedRecords == projectedRecords.Count
                && rows.Length == projectedRecords.Count
                && RowsMatch(rows, projectedRecords);

            if (!matchesDatabase)
            {
                await ReplaceDatabaseFromProjectionAsync(db, projectedRecords, digest, cancellationToken);
                return projectedRecords;
            }

            return rows.Select(ToMovie).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task WriteAsync(IReadOnlyList<ManagedMovieFile> records, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            await WriteAsyncCoreAsync(db, records, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WriteAsyncCoreAsync(LibraryDbContext db, IReadOnlyList<ManagedMovieFile> records, CancellationToken cancellationToken)
    {
        ValidateRecords(records);
        var normalized = records.Select(record => record with { IsPresent = true }).ToArray();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(normalized, JsonOptions);
        if (bytes.Length is <= 0 or > MaximumProjectionBytes)
            throw new InvalidDataException("The managed-file registry exceeds its storage limit.");
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));

        // Write the old-binary-readable projection first. If the database transaction is
        // interrupted, its stored hash will differ and the next reader imports this version.
        await WriteProjectionFileAsync(bytes, cancellationToken);
        await ReplaceDatabaseFromProjectionAsync(db, normalized, digest, cancellationToken);
    }

    private async Task ReplaceDatabaseFromProjectionAsync(LibraryDbContext db, IReadOnlyList<ManagedMovieFile> records,
        string digest, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.ManagedMovieRegistry.ExecuteDeleteAsync(cancellationToken);
        db.ManagedMovieRegistry.AddRange(records.Select((movie, index) => ToRow(movie, index)));
        var marker = await db.LegacyStateImports.SingleOrDefaultAsync(row => row.Component == Component, cancellationToken);
        if (marker is null)
        {
            marker = new LegacyStateImportRow { Component = Component };
            db.LegacyStateImports.Add(marker);
        }
        marker.SourceSha256 = digest;
        marker.ImportedRecords = records.Count;
        marker.ImportedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<ProjectionRead> ReadProjectionAsync(CancellationToken cancellationToken)
    {
        var directory = new DirectoryInfo(StateRoot);
        if (!directory.Exists || directory.LinkTarget is not null || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The managed-file registry directory is unsafe.");
        var info = new FileInfo(ProjectionPath);
        if (info.LinkTarget is not null || (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0))
            throw new InvalidDataException("The managed-file registry is a symbolic link.");
        if (!info.Exists)
            return new ProjectionRead(false, false, null, null);
        if (info.Length is <= 0 or > MaximumProjectionBytes)
            return new ProjectionRead(true, true, null, null);

        try
        {
            await using var stream = new FileStream(ProjectionPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 32 * 1024, useAsync: true);
            if (stream.Length is <= 0 or > MaximumProjectionBytes)
                return new ProjectionRead(true, true, null, null);
            using var buffer = new MemoryStream((int)stream.Length);
            await stream.CopyToAsync(buffer, cancellationToken);
            if (buffer.Length is <= 0 or > MaximumProjectionBytes)
                return new ProjectionRead(true, true, null, null);
            var bytes = buffer.ToArray();
            var records = JsonSerializer.Deserialize<List<ManagedMovieFile>>(bytes, JsonOptions);
            if (records is null || records.Count > MaximumRecords)
                return new ProjectionRead(true, true, null, null);
            ValidateRecords(records);
            return new ProjectionRead(true, false, bytes, records);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return new ProjectionRead(true, true, null, null);
        }
    }

    private async Task WriteProjectionFileAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        if (bytes.Length > MaximumProjectionBytes) throw new InvalidDataException("The managed-file registry exceeds its storage limit.");
        var temporary = Path.Combine(StateRoot, $".managed-movies-{Guid.NewGuid():N}.tmp");
        try
        {
            var streamOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough
            };
            if (OperatingSystem.IsLinux()) streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(temporary, streamOptions))
            {
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, ProjectionPath, overwrite: true);
            if (OperatingSystem.IsLinux()) JsonFileApplicationSettingsStore.SettingsDirectoryDurability.Sync(StateRoot);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private void ValidateRecords(IReadOnlyList<ManagedMovieFile> records)
    {
        if (records.Count > MaximumRecords
            || records.Select(record => record.ContentId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != records.Count)
            throw new InvalidDataException("The managed-file registry contains duplicate or excessive entries.");
        foreach (var movie in records)
        {
            if (movie is null || string.IsNullOrWhiteSpace(movie.ContentId) || movie.ContentId.Length > 512
                || string.IsNullOrWhiteSpace(movie.Title) || movie.Title.Length > 2048
                || string.IsNullOrWhiteSpace(movie.FileName) || movie.FileName.Length > 512
                || movie.FileName is "." or ".." || movie.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || movie.FileName.Contains(Path.DirectorySeparatorChar) || movie.FileName.Contains(Path.AltDirectorySeparatorChar)
                || string.IsNullOrWhiteSpace(movie.FullPath) || movie.FullPath.Length > 4096 || movie.SizeBytes < 0
                || movie.DownloadedAt.Offset != TimeSpan.Zero)
                throw new InvalidDataException("The managed-file registry contains an invalid entry.");

            string fullPath;
            try { fullPath = Path.GetFullPath(movie.FullPath); }
            catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
            {
                throw new InvalidDataException("The managed-file registry contains an invalid path.");
            }
            var prefix = MediaRoot.EndsWith(Path.DirectorySeparatorChar) ? MediaRoot : MediaRoot + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                || !string.Equals(Path.GetFileName(fullPath), movie.FileName,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException("The managed-file registry contains a path outside the configured media root.");
        }
    }

    private static bool RowsMatch(IReadOnlyList<ManagedMovieRegistryRow> rows, IReadOnlyList<ManagedMovieFile> movies)
    {
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var movie = movies[index];
            if (!string.Equals(row.ContentId, movie.ContentId, StringComparison.OrdinalIgnoreCase)
                || row.Title != movie.Title || row.FileName != movie.FileName || row.FullPath != movie.FullPath
                || row.SizeBytes != movie.SizeBytes || row.DownloadedAt != movie.DownloadedAt
                || row.LastWriteTimeUtc != movie.LastWriteTimeUtc || row.SortOrder != index)
                return false;
        }
        return true;
    }

    private static ManagedMovieRegistryRow ToRow(ManagedMovieFile movie, int index) => new()
    {
        ContentId = movie.ContentId,
        Title = movie.Title,
        FileName = movie.FileName,
        FullPath = movie.FullPath,
        SizeBytes = movie.SizeBytes,
        DownloadedAt = movie.DownloadedAt,
        LastWriteTimeUtc = DateTime.SpecifyKind(movie.LastWriteTimeUtc, DateTimeKind.Utc),
        SortOrder = index
    };

    private static ManagedMovieFile ToMovie(ManagedMovieRegistryRow row) => new(
        row.ContentId,
        row.Title,
        row.FileName,
        row.FullPath,
        row.SizeBytes,
        row.DownloadedAt,
        DateTime.SpecifyKind(row.LastWriteTimeUtc, DateTimeKind.Utc));

    private sealed record ProjectionRead(bool Exists, bool Invalid, byte[]? Bytes, List<ManagedMovieFile>? Records);
}
