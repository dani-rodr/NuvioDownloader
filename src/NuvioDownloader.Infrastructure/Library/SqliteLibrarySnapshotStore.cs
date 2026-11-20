using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Text.Json;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Logging;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Infrastructure.Nuvio;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class SqliteLibrarySnapshotStore(
    IDbContextFactory<LibraryDbContext> contexts,
    INuvioLibraryClient nuvio,
    IMaintenanceGate maintenanceGate,
    CacheGenerationStore generations,
    IHostApplicationLifetime lifetime,
    ILogger<SqliteLibrarySnapshotStore> logger,
    IApplicationEventLog? eventLog = null,
    TimeSpan? checkTimeout = null,
    LibraryProfileSelectionGate? profileSelectionGate = null) : ILibrarySnapshotStore
{
    private readonly TimeSpan _checkTimeout = checkTimeout ?? TimeSpan.FromMinutes(10);
    private readonly object _checkSync = new();
    private readonly SemaphoreSlim _snapshotAdmissionGate = new(1, 1);
    private readonly LibraryProfileSelectionGate _profileSelectionGate = profileSelectionGate ?? new LibraryProfileSelectionGate();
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
        await _profileSelectionGate.WaitAsync(cancellationToken);
        try
        {
            if (!generations.IsLibraryTrusted) return PendingCredentialStatus();
            _checking = true;
            var profile = generations.Current.ProfileGeneration;
            using var operation = maintenanceGate.EnterOperation("Nuvio library check");
            var started = DateTimeOffset.UtcNow;
            var applicationToken = cancellationToken;
            using var checkTimeout = CancellationTokenSource.CreateLinkedTokenSource(applicationToken);
            checkTimeout.CancelAfter(_checkTimeout);
            cancellationToken = checkTimeout.Token;
            var attemptId = Guid.NewGuid().ToString("N");
            var stage = "fetch";
            if (eventLog is not null)
                await eventLog.WriteAsync("Information", "library.check_started",
                    "Nuvio library check started.", correlationId: attemptId, cancellationToken: cancellationToken);
            IReadOnlyList<SavedMovie> fetched;
            try
            {
                fetched = NormalizeMovies(await nuvio.GetSavedMoviesAsync(checkTimeout.Token));
            }
            catch (OperationCanceledException) when (applicationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (checkTimeout.IsCancellationRequested)
            {
                logger.LogWarning("Nuvio library check reached its time limit.");
                await RecordFailureAsync(trigger, profile, started, "library-check-timeout", applicationToken);
                if (eventLog is not null)
                    await eventLog.WriteAsync("Error", "library.check_timeout", "Nuvio library check exceeded its time limit.",
                        correlationId: attemptId, cancellationToken: applicationToken);
                return await GetStatusAsync(applicationToken);
            }
            catch (Exception fetchException)
            {
                var safeError = fetchException switch
                {
                    NuvioApiClient.NuvioLibraryException nuvioException => nuvioException.SafeCode,
                    HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => "nuvio-authentication-failed",
                    HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "nuvio-rate-limited",
                    HttpRequestException exception when exception.StatusCode is { } status && (int)status >= 500 => "nuvio-service-error",
                    HttpRequestException => "remote-request-failed",
                    JsonException => "invalid-library-response",
                    _ => "library-check-failed"
                };
                logger.LogWarning("Nuvio library check failed at stage {Stage} ({SafeError}, {ExceptionType}, attempt {AttemptId}).",
                    stage, safeError, fetchException.GetType().Name, attemptId);
                await RecordFailureAsync(trigger, profile, started, safeError, applicationToken);
                if (eventLog is not null)
                    await eventLog.WriteAsync("Error", "library.check_failed",
                        $"Nuvio library check failed during {stage} ({safeError}; {fetchException.GetType().Name}).",
                        correlationId: attemptId, cancellationToken: applicationToken);
                return await GetStatusAsync(applicationToken);
            }

            try
            {
            stage = "snapshot-write";
            await _snapshotAdmissionGate.WaitAsync(cancellationToken);
            try
            {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var existingRows = await db.Movies.Where(movie => movie.ProfileGeneration == profile).ToArrayAsync(cancellationToken);
            var existing = existingRows.ToDictionary(movie => movie.ContentId, StringComparer.OrdinalIgnoreCase);
            Validate(fetched);
            var now = DateTimeOffset.UtcNow;
            var profileState = await db.Profiles.SingleOrDefaultAsync(item => item.ProfileGeneration == profile, cancellationToken);
            var baseline = profileState?.HasSuccessfulSnapshot != true;
            var incoming = fetched.Select(movie => movie.ContentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var movie in fetched)
            {
                if (existing.TryGetValue(movie.ContentId, out var row))
                {
                    if (!string.IsNullOrWhiteSpace(movie.Id) && movie.Id != movie.ContentId) row.Id = Limit(movie.Id, 512);
                    if (!string.IsNullOrWhiteSpace(movie.Title) && movie.Title != movie.ContentId) row.Title = Limit(movie.Title, 2048);
                    if (!string.IsNullOrWhiteSpace(movie.ReleaseInfo)) row.ReleaseInfo = Limit(movie.ReleaseInfo, 256);
                    if (movie.AddedAt != DateTimeOffset.UnixEpoch) row.AddedAt = movie.AddedAt;
                    var poster = SafePoster(movie.PosterUrl, movie.ContentId);
                    if (poster is not null) row.PosterUrl = poster;
                    if (movie.Description is not null) row.Description = LimitNullable(movie.Description, 8192);
                    row.LastSeenAt = now;
                    row.RemovedAt = null;
                    row.IsSaved = true;
                }
                else
                {
                    db.Movies.Add(new LibraryMovieRow
                    {
                        ContentId = Limit(movie.ContentId, 512),
                        ProfileGeneration = profile,
                        Id = Limit(movie.Id, 512),
                        Title = Limit(movie.Title, 2048),
                        ReleaseInfo = Limit(movie.ReleaseInfo, 256),
                        AddedAt = movie.AddedAt,
                        PosterUrl = SafePoster(movie.PosterUrl, movie.ContentId),
                        Description = LimitNullable(movie.Description, 8192),
                        FirstSeenAt = now,
                        LastSeenAt = now,
                        IsSaved = true
                    });
                }
            }

            foreach (var row in existing.Values.Where(row => row.IsSaved && !incoming.Contains(row.ContentId)))
            {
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
            var historyCutoff = now.AddDays(-90);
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
            }
            catch (OperationCanceledException) when (checkTimeout.IsCancellationRequested && !applicationToken.IsCancellationRequested)
            {
                logger.LogWarning("Nuvio library check exceeded its time limit during {Stage} (attempt {AttemptId}).", stage, attemptId);
                await RecordFailureAsync(trigger, profile, started, "library-check-timeout", applicationToken);
                if (eventLog is not null)
                    await eventLog.WriteAsync("Error", "library.check_timeout",
                        $"Nuvio library check exceeded its time limit during {stage}.",
                        correlationId: attemptId, cancellationToken: applicationToken);
                return await GetStatusAsync(applicationToken);
            }
            catch (OperationCanceledException) when (applicationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception persistException)
            {
                var safeError = persistException is NuvioApiClient.NuvioLibraryException nuvioException
                    ? nuvioException.SafeCode
                    : stage == "snapshot-write" ? "snapshot-write-failed" : "library-check-failed";
                logger.LogWarning("Nuvio library check failed at stage {Stage} ({SafeError}, {ExceptionType}, attempt {AttemptId}).",
                    stage, safeError, persistException.GetType().Name, attemptId);
                await RecordFailureAsync(trigger, profile, started, safeError, applicationToken);
                if (eventLog is not null)
                    await eventLog.WriteAsync("Error", "library.check_failed",
                        $"Nuvio library check failed during {stage} ({safeError}; {persistException.GetType().Name}).",
                        correlationId: attemptId, cancellationToken: applicationToken);
                return await GetStatusAsync(applicationToken);
            }
            logger.LogInformation("Nuvio library check completed with {MovieCount} movies.", fetched.Count);
            if (eventLog is not null)
                await eventLog.WriteAsync("Information", "library.check_completed",
                    $"Nuvio library check completed with {fetched.Count} saved movies.", correlationId: attemptId,
                    cancellationToken: cancellationToken);
            return await GetStatusAsync(cancellationToken);
        }
        finally
        {
            _checking = false;
            _profileSelectionGate.Release();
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
        if (movies.Count > 50_000)
        {
            throw new NuvioApiClient.NuvioLibraryException("library-item-limit-exceeded");
        }
        if (movies.Any(movie => string.IsNullOrWhiteSpace(movie.ContentId) || movie.ContentId.Length > 512))
        {
            throw new NuvioApiClient.NuvioLibraryException("library-item-identity-missing");
        }
    }

    private static IReadOnlyList<SavedMovie> NormalizeMovies(IReadOnlyList<SavedMovie> movies)
    {
        var normalized = new Dictionary<string, SavedMovie>(StringComparer.OrdinalIgnoreCase);
        foreach (var movie in movies)
        {
            if (string.IsNullOrWhiteSpace(movie.ContentId))
            {
                normalized[string.Empty] = movie;
                continue;
            }

            if (!normalized.TryGetValue(movie.ContentId, out var existing))
            {
                normalized[movie.ContentId] = movie;
                continue;
            }

            normalized[movie.ContentId] = existing with
            {
                Id = Prefer(existing.Id, movie.Id),
                Title = existing.Title == existing.ContentId ? Prefer(movie.Title, existing.Title) : existing.Title,
                ReleaseInfo = Prefer(existing.ReleaseInfo, movie.ReleaseInfo),
                AddedAt = existing.AddedAt == DateTimeOffset.UnixEpoch ? movie.AddedAt : existing.AddedAt,
                PosterUrl = existing.PosterUrl ?? movie.PosterUrl,
                Description = existing.Description ?? movie.Description
            };
        }
        return normalized.Values.ToArray();
    }

    private static string Prefer(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) && first != "null" ? first : second ?? string.Empty;

    private static SavedMovie ToMovie(LibraryMovieRow row) => new(
        row.Id, row.ContentId, row.Title, row.ReleaseInfo, row.AddedAt,
        SafePoster(row.PosterUrl, row.ContentId), row.Description, row.FirstSeenAt);

    private static string Limit(string? value, int maximum) =>
        (value ?? string.Empty).Length <= maximum ? value ?? string.Empty : value![..maximum];

    private static string? LimitNullable(string? value, int maximum) =>
        value is null || value.Length <= maximum ? value : value[..maximum];

    private static string? SafePoster(string? value, string contentId)
    {
        if (value is { Length: <= 4096 }
            && Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && uri.IsDefaultPort
            && string.IsNullOrEmpty(uri.UserInfo)
            && string.IsNullOrEmpty(uri.Query)
            && string.IsNullOrEmpty(uri.Fragment))
        {
            if (uri.Host.Equals("image.tmdb.org", StringComparison.OrdinalIgnoreCase)
                && uri.AbsolutePath.StartsWith("/t/p/", StringComparison.Ordinal)) return Limit(value, 4096);

            // Accept only Metahub's fixed small-poster endpoint keyed by an IMDb ID.
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (uri.Host.Equals("images.metahub.space", StringComparison.OrdinalIgnoreCase)
                && segments.Length == 4
                && segments[0].Equals("poster", StringComparison.Ordinal)
                && segments[1].Equals("small", StringComparison.Ordinal)
                && IsImdbId(segments[2])
                && segments[3].Equals("img", StringComparison.Ordinal)) return Limit(value, 4096);
        }

        // Nuvio may omit poster URLs even when its content ID is an IMDb ID. Build the
        // same fixed, allowlisted Metahub URL used by Nuvio's Watch Progress page.
        return IsImdbId(contentId) ? $"https://images.metahub.space/poster/small/{contentId}/img" : null;
    }

    private static bool IsImdbId(string value) => value.Length is > 2 and <= 32
        && value.StartsWith("tt", StringComparison.OrdinalIgnoreCase)
        && value[2..].All(char.IsAsciiDigit);
}
