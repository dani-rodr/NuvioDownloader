using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class SqliteSourceSizeEstimateStore(
    IDbContextFactory<LibraryDbContext> contexts,
    CacheGenerationStore generations,
    IOptions<MediaOptions> mediaOptions,
    TimeProvider timeProvider) : ISourceSizeEstimateStore
{
    private const int PolicyVersion = 1;
    private TimeProvider Clock => timeProvider;

    public SourceEstimateContext CaptureContext()
    {
        var current = generations.Current;
        return new SourceEstimateContext(current.ProfileGeneration, current.SourceGeneration);
    }

    public bool IsCurrent(SourceEstimateContext context)
    {
        var current = generations.Current;
        return generations.AreSourcesTrusted
            && current.ProfileGeneration == context.ProfileGeneration
            && current.SourceGeneration == context.SourceGeneration;
    }

    public async Task<SourceSizeEstimate?> GetFreshAsync(string contentId, SourceEstimateContext scope, CancellationToken cancellationToken = default)
    {
        if (!IsCurrent(scope)) return null;
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var row = await db.Estimates.AsNoTracking().SingleOrDefaultAsync(estimate =>
            estimate.ContentId == contentId
            && estimate.ProfileGeneration == scope.ProfileGeneration
            && estimate.SourceGeneration == scope.SourceGeneration
            && estimate.PolicyVersion == PolicyVersion,
            cancellationToken);
        if (!IsCurrent(scope) || row is null || !IsValid(row) || row.ExpiresAt <= Clock.GetUtcNow())
        {
            return null;
        }
        return
            new SourceSizeEstimate(row.ContentId, row.SizeBytes, row.Status == "Available", row.CheckedAt, row.ExpiresAt);
    }

    public async Task<IReadOnlyDictionary<string, SourceSizeEstimate>> GetFreshBatchAsync(
        IReadOnlyCollection<string> contentIds,
        CancellationToken cancellationToken = default)
    {
        var distinctIds = contentIds.Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var result = new Dictionary<string, SourceSizeEstimate>(StringComparer.OrdinalIgnoreCase);
        var scope = CaptureContext();
        if (!IsCurrent(scope)) return result;
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        for (var offset = 0; offset < distinctIds.Length; offset += 500)
        {
            var batch = distinctIds.Skip(offset).Take(500).ToArray();
            var rows = await db.Estimates.AsNoTracking().Where(estimate =>
                batch.Contains(estimate.ContentId)
                && estimate.ProfileGeneration == scope.ProfileGeneration
                && estimate.SourceGeneration == scope.SourceGeneration
                && estimate.PolicyVersion == PolicyVersion).ToArrayAsync(cancellationToken);
            foreach (var row in rows)
            {
                if (IsValid(row) && row.ExpiresAt > Clock.GetUtcNow())
                {
                    result[row.ContentId] = new SourceSizeEstimate(row.ContentId, row.SizeBytes, row.Status == "Available", row.CheckedAt, row.ExpiresAt);
                }
            }
        }
        return IsCurrent(scope) ? result : new Dictionary<string, SourceSizeEstimate>(StringComparer.OrdinalIgnoreCase);
    }

    public async Task SaveAsync(SourceSizeEstimate estimate, SourceEstimateContext scope, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(estimate.ContentId) || estimate.ContentId.Length > 512
            || estimate.SizeBytes is <= 0 || estimate.SizeBytes > mediaOptions.Value.MaximumDownloadBytes
            || (!estimate.HasUsableSource && estimate.SizeBytes is not null)
            || estimate.ExpiresAt <= estimate.CheckedAt
            || estimate.ExpiresAt - estimate.CheckedAt > TimeSpan.FromMinutes(5))
        {
            throw new InvalidOperationException("The source-size estimate is invalid.");
        }

        if (!IsCurrent(scope)) return;
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var cutoff = (Clock.GetUtcNow() - TimeSpan.FromDays(1)).UtcTicks;
        await db.Database.ExecuteSqlAsync($"DELETE FROM SourceSizeEstimates WHERE rowid IN (SELECT rowid FROM SourceSizeEstimates WHERE ExpiresAt < {cutoff} LIMIT 1000)", cancellationToken);
        var status = estimate.HasUsableSource ? "Available" : "NoSources";
        var size = estimate.SizeBytes;
        var checkedAt = estimate.CheckedAt.UtcTicks;
        var expiresAt = estimate.ExpiresAt.UtcTicks;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO SourceSizeEstimates(ContentId, ProfileGeneration, SourceGeneration, PolicyVersion, Status, SizeBytes, CheckedAt, ExpiresAt)
            VALUES ({estimate.ContentId}, {scope.ProfileGeneration}, {scope.SourceGeneration}, {PolicyVersion}, {status}, {size}, {checkedAt}, {expiresAt})
            ON CONFLICT(ContentId, ProfileGeneration, SourceGeneration, PolicyVersion)
            DO UPDATE SET Status = excluded.Status, SizeBytes = excluded.SizeBytes, CheckedAt = excluded.CheckedAt, ExpiresAt = excluded.ExpiresAt
            """, cancellationToken);
        if (!IsCurrent(scope))
        {
            await transaction.RollbackAsync(cancellationToken);
            return;
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, InitialSourceCheck>> GetInitialChecksAsync(
        IReadOnlyCollection<string> contentIds,
        SourceEstimateContext scope,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, InitialSourceCheck>(StringComparer.OrdinalIgnoreCase);
        if (!IsCurrent(scope)) return result;
        var distinctIds = contentIds.Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        for (var offset = 0; offset < distinctIds.Length; offset += 500)
        {
            var batch = distinctIds.Skip(offset).Take(500).ToArray();
            var rows = await db.InitialSourceChecks.AsNoTracking().Where(check =>
                batch.Contains(check.ContentId)
                && check.ProfileGeneration == scope.ProfileGeneration
                && check.SourceGeneration == scope.SourceGeneration
                && check.PolicyVersion == PolicyVersion).ToArrayAsync(cancellationToken);
            foreach (var row in rows)
            {
                if (!Enum.TryParse<InitialSourceCheckStatus>(row.Status, out var status)
                    || !Enum.IsDefined(status)
                    || !IsValidInitialResult(status, row.SizeBytes)
                    || row.RetryCount is < 0 or > 16
                    || row.NextRetryAt is { } retryAt && (retryAt < row.CheckedAt || retryAt > row.CheckedAt.AddHours(6)))
                {
                    continue;
                }
                result[row.ContentId] = new InitialSourceCheck(row.ContentId, status, row.SizeBytes, row.CheckedAt, row.RetryCount, row.NextRetryAt);
            }
        }
        return IsCurrent(scope) ? result : new Dictionary<string, InitialSourceCheck>(StringComparer.OrdinalIgnoreCase);
    }

    public async Task SaveInitialCheckAsync(InitialSourceCheck check, SourceEstimateContext scope, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(check.ContentId) || check.ContentId.Length > 512
            || !Enum.IsDefined(check.Status) || !IsValidInitialResult(check.Status, check.SizeBytes)
            || check.RetryCount is < 0 or > 16
            || check.NextRetryAt is { } validatedRetryAt && (validatedRetryAt < check.CheckedAt || validatedRetryAt > check.CheckedAt.AddHours(6))
            || check.CheckedAt > Clock.GetUtcNow().AddMinutes(2))
        {
            throw new InvalidOperationException("The initial source-check result is invalid.");
        }
        if (!IsCurrent(scope)) return;

        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var retryCount = check.RetryCount;
        var nextRetryAt = check.NextRetryAt;
        if (check.Status is InitialSourceCheckStatus.NoSources or InitialSourceCheckStatus.Failed && nextRetryAt is null)
        {
            var prior = await db.InitialSourceChecks.AsNoTracking().SingleOrDefaultAsync(row => row.ContentId == check.ContentId
                && row.ProfileGeneration == scope.ProfileGeneration && row.SourceGeneration == scope.SourceGeneration
                && row.PolicyVersion == PolicyVersion, cancellationToken);
            retryCount = Math.Min(Math.Max(retryCount, prior?.RetryCount ?? 0) + 1, 16);
            nextRetryAt = check.CheckedAt.AddMinutes(Math.Min(360, 5 * Math.Pow(2, Math.Min(retryCount - 1, 7))));
        }
        var status = check.Status.ToString();
        var checkedAt = check.CheckedAt.UtcTicks;
        var size = check.SizeBytes;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO InitialSourceChecks(ContentId, ProfileGeneration, SourceGeneration, PolicyVersion, Status, SizeBytes, CheckedAt, RetryCount, NextRetryAt)
            VALUES ({check.ContentId}, {scope.ProfileGeneration}, {scope.SourceGeneration}, {PolicyVersion}, {status}, {size}, {checkedAt}, {retryCount}, {(nextRetryAt.HasValue ? nextRetryAt.Value.UtcTicks : null)})
            ON CONFLICT(ContentId, ProfileGeneration, SourceGeneration, PolicyVersion)
            DO UPDATE SET Status = excluded.Status, SizeBytes = excluded.SizeBytes, CheckedAt = excluded.CheckedAt,
                RetryCount = excluded.RetryCount, NextRetryAt = excluded.NextRetryAt
            """, cancellationToken);
        if (!IsCurrent(scope))
        {
            await transaction.RollbackAsync(cancellationToken);
            return;
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task ClearInitialCheckAsync(string contentId, SourceEstimateContext scope, CancellationToken cancellationToken = default)
    {
        if (!IsCurrent(scope)) return;
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await db.InitialSourceChecks.Where(check => check.ContentId == contentId
            && check.ProfileGeneration == scope.ProfileGeneration
            && check.SourceGeneration == scope.SourceGeneration
            && check.PolicyVersion == PolicyVersion).ExecuteDeleteAsync(cancellationToken);
    }

    private bool IsValidInitialResult(InitialSourceCheckStatus status, long? sizeBytes) => status switch
    {
        InitialSourceCheckStatus.Available => sizeBytes is > 0 && sizeBytes <= mediaOptions.Value.MaximumDownloadBytes,
        InitialSourceCheckStatus.Checking or InitialSourceCheckStatus.SizeUnavailable
            or InitialSourceCheckStatus.NoSources or InitialSourceCheckStatus.Failed => sizeBytes is null,
        _ => false
    };

    private bool IsValid(SourceSizeEstimateRow row)
    {
        var duration = row.ExpiresAt - row.CheckedAt;
        return (row.Status is "Available" or "NoSources")
            && (row.SizeBytes is null || row.SizeBytes > 0 && row.SizeBytes <= mediaOptions.Value.MaximumDownloadBytes)
            && (row.Status != "NoSources" || row.SizeBytes is null)
            && duration > TimeSpan.Zero
            && duration <= TimeSpan.FromMinutes(5);
    }
}
