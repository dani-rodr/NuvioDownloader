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
            if (marker is null)
            {
                if (rows.Length != 0)
                    throw new InvalidDataException("Managed-file registry initialization is inconsistent; refusing to assume the registry is empty.");
                var projection = await ReadProjectionAsync(cancellationToken);
                if (projection.Invalid)
                    throw new InvalidDataException("The legacy managed-file registry is corrupt; refusing to assume it is empty.");
                var imported = projection.Records ?? [];
                await ReplaceDatabaseAsync(db, imported, cancellationToken);
                DeleteLegacyProjection();
                return imported;
            }

            var current = rows.Select(ToMovie).ToArray();
            if (marker.ImportedRecords != current.Length)
                throw new InvalidDataException("Managed-file registry import metadata does not match the SQLite records.");
            ValidateRecords(current);
            DeleteLegacyProjection();
            return current;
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
            var marker = await db.LegacyStateImports.AsNoTracking().SingleOrDefaultAsync(
                row => row.Component == Component, cancellationToken);
            if (marker is null)
            {
                if (await db.ManagedMovieRegistry.AnyAsync(cancellationToken))
                    throw new InvalidDataException("Managed-file registry initialization is inconsistent; refusing to overwrite unmarked rows.");
                var projection = await ReadProjectionAsync(cancellationToken);
                if (projection.Invalid)
                    throw new InvalidDataException("The legacy managed-file registry is corrupt; refusing to assume it is empty.");
                await ReplaceDatabaseAsync(db, projection.Records ?? [], cancellationToken);
                DeleteLegacyProjection();
            }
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
        await ReplaceDatabaseAsync(db, normalized, cancellationToken);
    }

    private async Task ReplaceDatabaseAsync(LibraryDbContext db, IReadOnlyList<ManagedMovieFile> records,
        CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(records, JsonOptions);
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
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

    private void DeleteLegacyProjection()
    {
        try
        {
            var directory = new DirectoryInfo(StateRoot);
            if (!directory.Exists || directory.LinkTarget is not null || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                return;
            var info = new FileInfo(ProjectionPath);
            if (info.Exists && info.LinkTarget is null && (info.Attributes & FileAttributes.ReparsePoint) == 0)
                info.Delete();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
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
                || movie.DownloadedAt.Offset != TimeSpan.Zero
                || movie.AutoManageMissingPolls is < 0 or > 2
                || (movie.IsAutomaticallyManaged && movie.NuvioAddedAt is null)
                || (!movie.IsAutomaticallyManaged && (movie.NuvioAddedAt is not null || movie.AutoManageMissingPolls != 0))
                || (movie.NuvioAddedAt is { Offset: var offset } && offset != TimeSpan.Zero))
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

    private static ManagedMovieRegistryRow ToRow(ManagedMovieFile movie, int index) => new()
    {
        ContentId = movie.ContentId,
        Title = movie.Title,
        FileName = movie.FileName,
        FullPath = movie.FullPath,
        SizeBytes = movie.SizeBytes,
        DownloadedAt = movie.DownloadedAt,
        LastWriteTimeUtc = DateTime.SpecifyKind(movie.LastWriteTimeUtc, DateTimeKind.Utc),
        SortOrder = index,
        IsAutomaticallyManaged = movie.IsAutomaticallyManaged,
        NuvioAddedAt = movie.NuvioAddedAt,
        AutoManageMissingPolls = Math.Clamp(movie.AutoManageMissingPolls, 0, 2)
    };

    private static ManagedMovieFile ToMovie(ManagedMovieRegistryRow row) => new(
        row.ContentId,
        row.Title,
        row.FileName,
        row.FullPath,
        row.SizeBytes,
        row.DownloadedAt,
        DateTime.SpecifyKind(row.LastWriteTimeUtc, DateTimeKind.Utc),
        IsAutomaticallyManaged: row.IsAutomaticallyManaged,
        NuvioAddedAt: row.NuvioAddedAt,
        AutoManageMissingPolls: row.AutoManageMissingPolls);

    private sealed record ProjectionRead(bool Exists, bool Invalid, byte[]? Bytes, List<ManagedMovieFile>? Records);
}
