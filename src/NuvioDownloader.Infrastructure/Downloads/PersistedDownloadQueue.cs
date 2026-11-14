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

    private readonly IDbContextFactory<LibraryDbContext>? _contexts;

    public PersistedDownloadQueue(string stateRoot, IDbContextFactory<LibraryDbContext>? contexts = null)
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

    public async Task AddAsync(SavedMovie movie, CancellationToken cancellationToken)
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

            jobs.Add(new PersistedJob(movie.Id, movie.ContentId, movie.Title, movie.ReleaseInfo, movie.AddedAt, null, 0, false));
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
        List<PersistedJob>? jobs = null;
        try
        {
            var info = new FileInfo(_path);
            if (!info.Exists)
            {
                jobs = await RecoverFromSqliteAsync(cancellationToken);
                if (jobs is null) return [];
                await WriteProjectionAsync(jobs, cancellationToken);
                return jobs;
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
            jobs = await RecoverFromSqliteAsync(cancellationToken) ?? [];
            await WriteProjectionAsync(jobs, cancellationToken);
        }
        catch (JsonException)
        {
            jobs = await RecoverFromSqliteAsync(cancellationToken)
                ?? throw new InvalidDataException("The persisted download queue is invalid and no verified SQLite recovery copy is available.");
            await WriteProjectionAsync(jobs, cancellationToken);
        }

        if (jobs is null) throw new InvalidDataException("The persisted download queue is invalid.");
        await SyncSqliteAsync(jobs, cancellationToken);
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

        Directory.CreateDirectory(_directory);
        var temporaryPath = Path.Combine(_directory, $".download-queue-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                SetPrivateMode(temporaryPath);
                await stream.WriteAsync(payload, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, _path, overwrite: true);
            await SyncSqliteAsync(jobs, cancellationToken);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static PendingDownload ToPending(PersistedJob job) => new(
        new SavedMovie(job.Id, job.ContentId, job.Title, job.ReleaseInfo, job.AddedAt, null, null),
        job.StagingFileName,
        job.BytesReceived,
        job.Cancelled);

    private async Task<List<PersistedJob>?> RecoverFromSqliteAsync(CancellationToken cancellationToken)
    {
        if (_contexts is null) return null;
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken);
        var rows = await db.DownloadRecovery.AsNoTracking().OrderBy(row => row.AddedAt).ToArrayAsync(cancellationToken);
        var marker = await db.LegacyStateImports.AsNoTracking().SingleOrDefaultAsync(
            row => row.Component == "download-queue", cancellationToken);
        if (marker is null && rows.Length == 0) return [];
        if (marker is null || marker.ImportedRecords != rows.Length)
            throw new InvalidDataException("The SQLite download recovery copy is ambiguous; refusing to requeue work.");
        var recovered = rows.Select(row => new PersistedJob(row.MovieId, row.ContentId, row.Title, row.ReleaseInfo,
            row.AddedAt, row.StagingFileName, row.BytesReceived, row.Cancelled)).ToList();
        if (recovered.Count > MaximumJobs || recovered.Any(job => !IsValid(job))
            || recovered.Select(job => job.ContentId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != recovered.Count)
            throw new InvalidDataException("The SQLite download recovery copy is invalid; refusing to requeue work.");
        return recovered;
    }

    private async Task SyncSqliteAsync(IReadOnlyList<PersistedJob> jobs, CancellationToken cancellationToken)
    {
        if (_contexts is null) return;
        await using var db = await _contexts.CreateDbContextAsync(cancellationToken);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new PersistedState(1, jobs.ToList()), JsonOptions);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.DownloadRecovery.ExecuteDeleteAsync(cancellationToken);
        db.DownloadRecovery.AddRange(jobs.Select(job => new DownloadRecoveryRow
        {
            ContentId = job.ContentId,
            MovieId = job.Id,
            Title = job.Title,
            ReleaseInfo = job.ReleaseInfo,
            AddedAt = job.AddedAt,
            StagingFileName = job.StagingFileName,
            BytesReceived = job.BytesReceived,
            Cancelled = job.Cancelled
        }));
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

    private async Task WriteProjectionAsync(List<PersistedJob> jobs, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_directory);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new PersistedState(1, jobs), JsonOptions);
        if (payload.Length is <= 0 or > MaximumStateBytes)
            throw new InvalidDataException("The persisted download queue exceeds its size limit.");
        var temporaryPath = Path.Combine(_directory, $".download-queue-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                SetPrivateMode(temporaryPath);
                await stream.WriteAsync(payload, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, _path, overwrite: true);
            await SyncSqliteAsync(jobs, cancellationToken);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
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

    private static void SetPrivateMode(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    internal sealed record PendingDownload(SavedMovie Movie, string? StagingFileName, long BytesReceived, bool Cancelled);
    private sealed record PersistedState(int SchemaVersion, List<PersistedJob> Jobs);
    private sealed record PersistedJob(string Id, string ContentId, string Title, string ReleaseInfo, DateTimeOffset AddedAt, string? StagingFileName, long BytesReceived, bool Cancelled = false);
}
