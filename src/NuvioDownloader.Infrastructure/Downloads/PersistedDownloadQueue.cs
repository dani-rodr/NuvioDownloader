using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Infrastructure.Library;

namespace NuvioDownloader.Infrastructure.Downloads;

internal sealed class PersistedDownloadQueue
{
    private const int MaximumJobs = 20;
    private const int MaximumStateBytes = 256 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _directory;
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _legacyProjectionCleanupDone;

    private readonly IDbContextFactory<LibraryDbContext> _contexts;

    public PersistedDownloadQueue(string stateRoot, IDbContextFactory<LibraryDbContext> contexts)
    {
        _directory = Path.GetFullPath(stateRoot);
        _path = Path.Combine(_directory, "download-queue.json");
        _contexts = contexts;
    }

    public async Task<IReadOnlyList<PendingDownload>> ReadAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var jobs = await ReadCoreAsync(cancellationToken);
            return jobs.Select(ToPending).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task AddAsync(SavedMovie movie, bool automaticallyManaged, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var jobs = await ReadCoreAsync(cancellationToken);
            if (jobs.Any(job => string.Equals(job.ContentId, movie.ContentId, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("A download for this movie is already in progress.");
            }
            if (jobs.Count >= MaximumJobs)
            {
                throw new InvalidOperationException("The download queue is full.");
            }

            jobs.Add(new PersistedJob(movie.Id, movie.ContentId, movie.Title, movie.ReleaseInfo, movie.AddedAt, null, 0, false, automaticallyManaged));
            await WriteCoreAsync(jobs, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RecordCheckpointAsync(string contentId, string stagingFileName, long bytesReceived, CancellationToken cancellationToken)
    {
        if (!IsSafeStagingFileName(stagingFileName) || bytesReceived < 0)
        {
            throw new InvalidOperationException("The download checkpoint is invalid.");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var jobs = await ReadCoreAsync(cancellationToken);
            var index = jobs.FindIndex(job => string.Equals(job.ContentId, contentId, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                throw new InvalidOperationException("The queued download checkpoint is missing.");
            }

            jobs[index] = jobs[index] with { StagingFileName = stagingFileName, BytesReceived = bytesReceived };
            await WriteCoreAsync(jobs, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MarkCancelledAsync(string contentId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var jobs = await ReadCoreAsync(cancellationToken);
            var index = jobs.FindIndex(job => string.Equals(job.ContentId, contentId, StringComparison.OrdinalIgnoreCase));
            if (index >= 0 && !jobs[index].Cancelled)
            {
                jobs[index] = jobs[index] with { Cancelled = true };
                await WriteCoreAsync(jobs, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearCheckpointAsync(string contentId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var jobs = await ReadCoreAsync(cancellationToken);
            var index = jobs.FindIndex(job => string.Equals(job.ContentId, contentId, StringComparison.OrdinalIgnoreCase));
            if (index >= 0 && jobs[index].StagingFileName is not null)
            {
                jobs[index] = jobs[index] with { StagingFileName = null, BytesReceived = 0 };
                await WriteCoreAsync(jobs, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveAsync(string contentId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var jobs = await ReadCoreAsync(cancellationToken);
            if (jobs.RemoveAll(job => string.Equals(job.ContentId, contentId, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                await WriteCoreAsync(jobs, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<PersistedJob>> ReadCoreAsync(CancellationToken cancellationToken)
    {
        return await ReadSqliteCoreAsync(cancellationToken);
    }

    private async Task<List<PersistedJob>> ReadSqliteCoreAsync(CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken);
        var rows = await db.DownloadRecovery.AsNoTracking().OrderBy(row => row.AddedAt).ToArrayAsync(cancellationToken);
        var marker = await db.LegacyStateImports.AsNoTracking().SingleOrDefaultAsync(
            row => row.Component == "download-queue", cancellationToken);
        if (marker is null)
        {
            if (rows.Length != 0)
                throw new InvalidDataException("Download recovery initialization is inconsistent; refusing to assume the queue is empty.");
            var imported = await ReadLegacyJsonCoreAsync(cancellationToken);
            await SyncSqliteAsync(imported, cancellationToken);
            DeleteLegacyProjection();
            _legacyProjectionCleanupDone = true;
            return imported;
        }

        var jobs = rows.Select(row => new PersistedJob(row.MovieId, row.ContentId, row.Title, row.ReleaseInfo,
            row.AddedAt, row.StagingFileName, row.BytesReceived, row.Cancelled, row.AutomaticallyManaged)).ToList();
        if (marker.ImportedRecords != jobs.Count || jobs.Count > MaximumJobs || jobs.Any(job => !IsValid(job))
            || jobs.Select(job => job.ContentId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != jobs.Count)
            throw new InvalidDataException("The SQLite download recovery state is invalid; refusing to requeue work.");
        if (!_legacyProjectionCleanupDone)
        {
            DeleteLegacyProjection();
            _legacyProjectionCleanupDone = true;
        }
        return jobs;
    }

    private async Task<List<PersistedJob>> ReadLegacyJsonCoreAsync(CancellationToken cancellationToken)
    {
        List<PersistedJob>? jobs = null;
        try
        {
            var info = new FileInfo(_path);
            if (info.LinkTarget is not null)
                throw new InvalidDataException("The legacy persisted download queue is a symbolic link.");
            if (!info.Exists)
            {
                return [];
            }
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length is <= 0 or > MaximumStateBytes)
            {
                throw new InvalidDataException("The persisted download queue is invalid.");
            }

            await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            if (stream.Length is <= 0 or > MaximumStateBytes)
            {
                throw new InvalidDataException("The persisted download queue is invalid.");
            }

            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken);
                if (read == 0)
                {
                    break;
                }
                if (buffer.Length + read > MaximumStateBytes)
                {
                    throw new InvalidDataException("The persisted download queue is invalid.");
                }
                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
            }
            buffer.Position = 0;
            var state = await JsonSerializer.DeserializeAsync<PersistedState>(buffer, JsonOptions, cancellationToken);
            if (state is null || state.SchemaVersion != 1 || state.Jobs is null || state.Jobs.Count > MaximumJobs
                || state.Jobs.Any(job => job is null || !IsValid(job))
                || state.Jobs.Select(job => job.ContentId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != state.Jobs.Count)
            {
                throw new InvalidDataException("The persisted download queue is invalid.");
            }
            jobs = state.Jobs;
        }
        catch (FileNotFoundException)
        {
            jobs = [];
        }
        catch (JsonException) { throw new InvalidDataException("The legacy persisted download queue is invalid."); }

        if (jobs is null) throw new InvalidDataException("The persisted download queue is invalid.");
        return jobs;
    }

    private async Task WriteCoreAsync(List<PersistedJob> jobs, CancellationToken cancellationToken)
    {
        if (jobs.Count > MaximumJobs
            || jobs.Any(job => job is null || !IsValid(job))
            || jobs.Select(job => job.ContentId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != jobs.Count)
        {
            throw new InvalidDataException("The persisted download queue is invalid.");
        }

        var payload = JsonSerializer.SerializeToUtf8Bytes(new PersistedState(1, jobs), JsonOptions);
        if (payload.Length is <= 0 or > MaximumStateBytes)
        {
            throw new InvalidDataException("The persisted download queue exceeds its size limit.");
        }

        await SyncSqliteAsync(jobs, cancellationToken);
    }

    private static PendingDownload ToPending(PersistedJob job) => new(
        new SavedMovie(job.Id, job.ContentId, job.Title, job.ReleaseInfo, job.AddedAt, null, null),
        job.StagingFileName,
        job.BytesReceived,
        job.Cancelled,
        job.AutomaticallyManaged);

    private async Task SyncSqliteAsync(IReadOnlyList<PersistedJob> jobs, CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new PersistedState(1, jobs.ToList()), JsonOptions);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var existing = await db.DownloadRecovery.ToDictionaryAsync(row => row.ContentId, StringComparer.OrdinalIgnoreCase, cancellationToken);
        var incoming = jobs.ToDictionary(job => job.ContentId, StringComparer.OrdinalIgnoreCase);
        foreach (var (contentId, row) in existing)
        {
            if (!incoming.ContainsKey(contentId)) db.DownloadRecovery.Remove(row);
        }
        foreach (var job in jobs)
        {
            if (existing.TryGetValue(job.ContentId, out var row))
            {
                row.MovieId = job.Id;
                row.Title = job.Title;
                row.ReleaseInfo = job.ReleaseInfo;
                row.AddedAt = job.AddedAt;
                row.StagingFileName = job.StagingFileName;
                row.BytesReceived = job.BytesReceived;
                row.Cancelled = job.Cancelled;
                row.AutomaticallyManaged = job.AutomaticallyManaged;
            }
            else
            {
                db.DownloadRecovery.Add(new DownloadRecoveryRow
                {
                    ContentId = job.ContentId,
                    MovieId = job.Id,
                    Title = job.Title,
                    ReleaseInfo = job.ReleaseInfo,
                    AddedAt = job.AddedAt,
                    StagingFileName = job.StagingFileName,
                    BytesReceived = job.BytesReceived,
                    Cancelled = job.Cancelled,
                    AutomaticallyManaged = job.AutomaticallyManaged
                });
            }
        }
        var marker = await db.LegacyStateImports.SingleOrDefaultAsync(row => row.Component == "download-queue", cancellationToken);
        if (marker is null)
        {
            marker = new LegacyStateImportRow { Component = "download-queue" };
            db.LegacyStateImports.Add(marker);
        }
        marker.SourceSha256 = digest;
        marker.ImportedRecords = jobs.Count;
        marker.ImportedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private void DeleteLegacyProjection()
    {
        try
        {
            var directory = new DirectoryInfo(_directory);
            if (!directory.Exists || directory.LinkTarget is not null || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                return;
            var info = new FileInfo(_path);
            if (info.Exists && info.LinkTarget is null && (info.Attributes & FileAttributes.ReparsePoint) == 0)
                info.Delete();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool IsValid(PersistedJob job) =>
        !string.IsNullOrWhiteSpace(job.Id) && job.Id.Length <= 256
        && !string.IsNullOrWhiteSpace(job.ContentId) && job.ContentId.Length <= 256
        && !string.IsNullOrWhiteSpace(job.Title) && job.Title.Length <= 512
        && job.ReleaseInfo is not null && job.ReleaseInfo.Length <= 256
        && job.AddedAt != default
        && job.BytesReceived >= 0
        && (job.StagingFileName is null ? job.BytesReceived == 0 : IsSafeStagingFileName(job.StagingFileName));

    private static bool IsSafeStagingFileName(string value) =>
        value.Length <= 512
        && string.Equals(Path.GetFileName(value), value, StringComparison.Ordinal)
        && value.EndsWith(".partial", StringComparison.Ordinal)
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    internal sealed record PendingDownload(SavedMovie Movie, string? StagingFileName, long BytesReceived, bool Cancelled, bool AutomaticallyManaged);
    private sealed record PersistedState(int SchemaVersion, List<PersistedJob> Jobs);
    private sealed record PersistedJob(string Id, string ContentId, string Title, string ReleaseInfo, DateTimeOffset AddedAt, string? StagingFileName, long BytesReceived, bool Cancelled = false, bool AutomaticallyManaged = false);
}
