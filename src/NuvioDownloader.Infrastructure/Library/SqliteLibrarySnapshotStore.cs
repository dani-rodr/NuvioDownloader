using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Movies;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class SqliteLibrarySnapshotStore(
    IDbContextFactory<LibraryDbContext> contexts,
    INuvioLibraryClient nuvio,
    IMaintenanceGate maintenanceGate,
    CacheGenerationStore generations,
    IHostApplicationLifetime lifetime,
    ILogger<SqliteLibrarySnapshotStore> logger) : ILibrarySnapshotStore
{
    private readonly object _checkSync = new();
    private readonly SemaphoreSlim _snapshotAdmissionGate = new(1, 1);
    private Task<LibraryCheckStatus>? _activeCheck;
    private volatile bool _checking;

    public async Task<LibrarySnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        if (!generations.IsLibraryTrusted)
        {
            return new LibrarySnapshot([], PendingCredentialStatus());
        }
        while (true)
        {
            var profile = generations.Current.ProfileGeneration;
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var rows = await db.Movies.AsNoTracking().Where(movie => movie.ProfileGeneration == profile && movie.IsSaved)
                .OrderByDescending(movie => movie.AddedAt).ToArrayAsync(cancellationToken);
            var status = await GetStatusAsync(db, profile, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            if (!generations.IsLibraryTrusted) return new LibrarySnapshot([], PendingCredentialStatus());
            if (profile == generations.Current.ProfileGeneration)
            {
                return new LibrarySnapshot(rows.Select(ToMovie).ToArray(), status);
            }
        }
    }

    public async Task<LibraryCheckStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        if (!generations.IsLibraryTrusted) return PendingCredentialStatus();
        while (true)
        {
            var profile = generations.Current.ProfileGeneration;
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var status = await GetStatusAsync(db, profile, cancellationToken);
            if (!generations.IsLibraryTrusted) return PendingCredentialStatus();
            if (profile == generations.Current.ProfileGeneration) return status;
        }
    }

    public async Task<IReadOnlyList<LibraryChange>> GetChangesAsync(CancellationToken cancellationToken = default)
    {
        if (!generations.IsLibraryTrusted) return [];
        while (true)
        {
            var profile = generations.Current.ProfileGeneration;
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var retentionCutoff = DateTimeOffset.UtcNow.AddDays(-90);
            var changes = await db.Changes.AsNoTracking()
                .Where(change => change.ProfileGeneration == profile && change.DetectedAt >= retentionCutoff)
                .OrderByDescending(change => change.DetectedAt)
                .Take(500)
                .ToArrayAsync(cancellationToken);
            if (!generations.IsLibraryTrusted) return [];
            if (profile == generations.Current.ProfileGeneration)
            {
                return changes.Select(change => new LibraryChange(change.ContentId, change.Title, change.ChangeType, change.DetectedAt)).ToArray();
            }
        }
    }

    public Task<LibraryCheckStatus> RunCheckAsync(string trigger, CancellationToken cancellationToken = default)
    {
        if (trigger is not ("startup" or "scheduled" or "manual"))
        {
            throw new ArgumentOutOfRangeException(nameof(trigger));
        }

        Task<LibraryCheckStatus> active;
        lock (_checkSync)
        {
            if (_activeCheck is null || _activeCheck.IsCompleted)
            {
                active = Task.Run(() => RunCheckCoreAsync(trigger, lifetime.ApplicationStopping), CancellationToken.None);
                _activeCheck = active;
            }
            else
            {
                active = _activeCheck;
            }
        }
        return active.WaitAsync(cancellationToken);
    }

    public async Task AdmitSavedMovieAsync(string contentId, Func<CancellationToken, Task> admission, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentId);
        ArgumentNullException.ThrowIfNull(admission);
        await _snapshotAdmissionGate.WaitAsync(cancellationToken);
        try
        {
            if (!generations.IsLibraryTrusted) throw new InvalidOperationException("The current Nuvio library context is unavailable; a new download cannot be queued.");
            var profile = generations.Current.ProfileGeneration;
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var isSaved = await db.Movies.AsNoTracking().AnyAsync(movie =>
                movie.ProfileGeneration == profile && movie.ContentId == contentId && movie.IsSaved, cancellationToken);
            if (!isSaved || profile != generations.Current.ProfileGeneration || !generations.IsLibraryTrusted)
            {
                throw new InvalidOperationException("This movie is not in the current saved Nuvio snapshot; a new download cannot be queued.");
            }
            await admission(cancellationToken);
        }
        finally
        {
            _snapshotAdmissionGate.Release();
        }
    }

    private async Task<LibraryCheckStatus> RunCheckCoreAsync(string trigger, CancellationToken cancellationToken)
    {
        try
        {
            if (!generations.IsLibraryTrusted) return PendingCredentialStatus();
            _checking = true;
            if (trigger == "manual")
            {
                var latest = await GetStatusAsync(cancellationToken);
                if (latest.LastCheckedAt is DateTimeOffset lastAttempt
                    && DateTimeOffset.UtcNow - lastAttempt < TimeSpan.FromMinutes(1))
                {
                    return latest;
                }
            }
            var profile = generations.Current.ProfileGeneration;
            using var operation = maintenanceGate.EnterOperation("Nuvio library check");
            var started = DateTimeOffset.UtcNow;
            using var checkTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            checkTimeout.CancelAfter(TimeSpan.FromMinutes(10));
            IReadOnlyList<SavedMovie> fetched;
            try
            {
                fetched = await nuvio.GetSavedMoviesAsync(checkTimeout.Token);
                Validate(fetched);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (checkTimeout.IsCancellationRequested)
            {
                logger.LogWarning("Nuvio library check reached its time limit.");
                await RecordFailureAsync(trigger, profile, started, "library-check-timeout", cancellationToken);
                return await GetStatusAsync(cancellationToken);
            }
            catch (Exception exception)
            {
                var safeError = exception switch
                {
                    HttpRequestException => "remote-request-failed",
                    InvalidOperationException => "invalid-library-response",
                    _ => "library-check-failed"
                };
                logger.LogWarning("Nuvio library check failed ({SafeError}).", safeError);
                await RecordFailureAsync(trigger, profile, started, safeError, cancellationToken);
                return await GetStatusAsync(cancellationToken);
            }

            await _snapshotAdmissionGate.WaitAsync(cancellationToken);
            try
            {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var existingRows = await db.Movies.Where(movie => movie.ProfileGeneration == profile).ToArrayAsync(cancellationToken);
            var existing = existingRows.ToDictionary(movie => movie.ContentId, StringComparer.OrdinalIgnoreCase);
            var now = DateTimeOffset.UtcNow;
            var profileState = await db.Profiles.SingleOrDefaultAsync(item => item.ProfileGeneration == profile, cancellationToken);
            var baseline = profileState?.HasSuccessfulSnapshot != true;
            var incoming = fetched.Select(movie => movie.ContentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var addedChanges = new List<(string ContentId, string Title)>();
            var removedChanges = new List<(string ContentId, string Title)>();

            foreach (var movie in fetched)
            {
                if (existing.TryGetValue(movie.ContentId, out var row))
                {
                    if (!baseline && !row.IsSaved)
                    {
                        addedChanges.Add((movie.ContentId, movie.Title));
                    }
                    row.Id = movie.Id;
                    row.Title = Limit(movie.Title, 2048);
                    row.ReleaseInfo = Limit(movie.ReleaseInfo, 256);
                    row.AddedAt = movie.AddedAt;
                    row.PosterUrl = SafePoster(movie.PosterUrl);
                    row.Description = LimitNullable(movie.Description, 8192);
                    row.LastSeenAt = now;
                    row.RemovedAt = null;
                    row.IsSaved = true;
                }
                else
                {
                    if (!baseline)
                    {
                        addedChanges.Add((movie.ContentId, movie.Title));
                    }
                    db.Movies.Add(new LibraryMovieRow
                    {
                        ContentId = Limit(movie.ContentId, 512),
                        ProfileGeneration = profile,
                        Id = Limit(movie.Id, 512),
                        Title = Limit(movie.Title, 2048),
                        ReleaseInfo = Limit(movie.ReleaseInfo, 256),
                        AddedAt = movie.AddedAt,
                        PosterUrl = SafePoster(movie.PosterUrl),
                        Description = LimitNullable(movie.Description, 8192),
                        FirstSeenAt = now,
                        LastSeenAt = now,
                        IsSaved = true
                    });
                }
            }

            foreach (var row in existing.Values.Where(row => row.IsSaved && !incoming.Contains(row.ContentId)))
            {
                if (!baseline)
                {
                    removedChanges.Add((row.ContentId, row.Title));
                }
                row.IsSaved = false;
                row.RemovedAt = now;
            }

            db.Checks.Add(new LibraryCheckRow
            {
                Trigger = trigger,
                ProfileGeneration = profile,
                Outcome = "success",
                StartedAt = started,
                CompletedAt = now,
                MovieCount = fetched.Count,
                IsBaseline = baseline
            });
            await db.SaveChangesAsync(cancellationToken);
            profileState ??= new LibraryProfileRow { ProfileGeneration = profile };
            profileState.HasSuccessfulSnapshot = true;
            profileState.LastSuccessfulRunId = db.ChangeTracker.Entries<LibraryCheckRow>().Single().Entity.Id;
            profileState.LastSucceededAt = now;
            profileState.MovieCount = fetched.Count;
            if (db.Entry(profileState).State == EntityState.Detached) db.Profiles.Add(profileState);
            foreach (var change in addedChanges)
            {
                db.Changes.Add(new LibraryChangeRow
                {
                    ContentId = Limit(change.ContentId, 512), ChangeType = "Added",
                    ProfileGeneration = profile,
                    Title = Limit(change.Title, 2048), DetectedAt = now, RunId = db.ChangeTracker.Entries<LibraryCheckRow>().Single().Entity.Id
                });
            }
            foreach (var change in removedChanges)
            {
                db.Changes.Add(new LibraryChangeRow
                {
                    ContentId = change.ContentId, ChangeType = "Removed",
                    ProfileGeneration = profile,
                    Title = change.Title, DetectedAt = now, RunId = db.ChangeTracker.Entries<LibraryCheckRow>().Single().Entity.Id
                });
            }
            var historyCutoff = now.AddDays(-90);
            await db.Changes.Where(change => change.ProfileGeneration == profile && change.DetectedAt < historyCutoff).Take(500)
                .ExecuteDeleteAsync(cancellationToken);
            await db.Checks.Where(check => check.ProfileGeneration == profile && check.CompletedAt != null && check.CompletedAt < historyCutoff)
                .OrderBy(check => check.Id).Take(500)
                .ExecuteDeleteAsync(cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            if (profile != generations.Current.ProfileGeneration)
            {
                await transaction.RollbackAsync(cancellationToken);
                return await GetStatusAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            }
            finally
            {
                _snapshotAdmissionGate.Release();
            }
            logger.LogInformation("Nuvio library check completed with {MovieCount} movies.", fetched.Count);
            return await GetStatusAsync(cancellationToken);
        }
        finally
        {
            _checking = false;
        }
    }

    private async Task RecordFailureAsync(string trigger, string profile, DateTimeOffset started, string safeError, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        db.Checks.Add(new LibraryCheckRow
        {
            Trigger = trigger,
            ProfileGeneration = profile,
            Outcome = "failed",
            StartedAt = started,
            CompletedAt = DateTimeOffset.UtcNow,
            SafeError = safeError
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<LibraryCheckStatus> GetStatusAsync(LibraryDbContext db, string profile, CancellationToken cancellationToken)
    {
        if (!generations.IsLibraryTrusted) return PendingCredentialStatus();
        var last = await db.Checks.AsNoTracking().Where(check => check.ProfileGeneration == profile).OrderByDescending(check => check.Id).FirstOrDefaultAsync(cancellationToken);
        var success = await db.Profiles.AsNoTracking().SingleOrDefaultAsync(item => item.ProfileGeneration == profile, cancellationToken);
        return new LibraryCheckStatus(success?.HasSuccessfulSnapshot == true, _checking, last?.CompletedAt,
            success?.LastSucceededAt, success?.MovieCount, last?.Outcome == "failed" ? last.SafeError : null);
    }

    private static LibraryCheckStatus PendingCredentialStatus() =>
        new(false, false, null, null, null, "credential-change-pending");

    private static void Validate(IReadOnlyList<SavedMovie> movies)
    {
        if (movies.Count > 50_000 || movies.Any(movie => string.IsNullOrWhiteSpace(movie.ContentId)
            || movie.ContentId.Length > 512 || string.IsNullOrWhiteSpace(movie.Id) || movie.Id.Length > 512
            || string.IsNullOrWhiteSpace(movie.Title)))
        {
            throw new InvalidOperationException("The library response is incomplete or invalid.");
        }
        if (movies.Select(movie => movie.ContentId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != movies.Count)
        {
            throw new InvalidOperationException("The library response contains duplicate movie IDs.");
        }
    }

    private static SavedMovie ToMovie(LibraryMovieRow row) => new(
        row.Id, row.ContentId, row.Title, row.ReleaseInfo, row.AddedAt, row.PosterUrl, row.Description);

    private static string Limit(string? value, int maximum) =>
        (value ?? string.Empty).Length <= maximum ? value ?? string.Empty : value![..maximum];

    private static string? LimitNullable(string? value, int maximum) =>
        value is null || value.Length <= maximum ? value : value[..maximum];

    private static string? SafePoster(string? value) =>
        value is { Length: <= 4096 }
        && Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals("image.tmdb.org", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.StartsWith("/t/p/", StringComparison.Ordinal)
        && string.IsNullOrEmpty(uri.UserInfo)
        && string.IsNullOrEmpty(uri.Query)
        && string.IsNullOrEmpty(uri.Fragment)
            ? Limit(value, 4096)
            : null;
}
