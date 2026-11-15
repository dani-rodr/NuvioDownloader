using Microsoft.EntityFrameworkCore;
using NuvioDownloader.Core.Abstractions;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class SqliteAutoManageSuppressionStore(
    IDbContextFactory<LibraryDbContext> contexts,
    CacheGenerationStore generations) : IAutoManageSuppressionStore
{
    private static readonly HashSet<string> Reasons = ["NoSources", "Evicted"];

    public async Task<IReadOnlySet<string>> GetSuppressedAsync(IReadOnlyCollection<string> contentIds,
        CancellationToken cancellationToken = default)
    {
        if (contentIds.Count == 0) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var generation = generations.Current.ProfileGeneration;
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var ids = contentIds.ToArray();
        var suppressed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in ids.Chunk(500))
        {
            var found = await db.AutoManageSuppressions.AsNoTracking()
                .Where(row => row.ProfileGeneration == generation && chunk.Contains(row.ContentId))
                .Select(row => new { row.ContentId, row.Reason })
                .ToArrayAsync(cancellationToken);
            foreach (var row in found)
            {
                if (!Reasons.Contains(row.Reason))
                    throw new InvalidDataException("The automatic-management suppression state is corrupt.");
                suppressed.Add(row.ContentId);
            }
        }
        return suppressed;
    }

    public async Task SuppressAsync(string contentId, string reason, CancellationToken cancellationToken = default)
    {
        ValidateContentId(contentId);
        if (!Reasons.Contains(reason)) throw new ArgumentException("The automatic-management suppression reason is unsupported.", nameof(reason));
        var generation = generations.Current.ProfileGeneration;
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var row = await db.AutoManageSuppressions.SingleOrDefaultAsync(item =>
            item.ProfileGeneration == generation && item.ContentId == contentId, cancellationToken);
        if (row is null)
        {
            db.AutoManageSuppressions.Add(new AutoManageSuppressionRow
            {
                ProfileGeneration = generation,
                ContentId = contentId,
                Reason = reason,
                SuppressedAt = DateTimeOffset.UtcNow
            });
        }
        else
        {
            row.Reason = reason;
            row.SuppressedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task ClearAsync(string contentId, CancellationToken cancellationToken = default)
    {
        ValidateContentId(contentId);
        var generation = generations.Current.ProfileGeneration;
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await db.AutoManageSuppressions.Where(row => row.ProfileGeneration == generation && row.ContentId == contentId)
            .ExecuteDeleteAsync(cancellationToken);
    }

    private static void ValidateContentId(string contentId)
    {
        if (string.IsNullOrWhiteSpace(contentId) || contentId.Length > 512)
            throw new ArgumentException("The movie content ID is invalid.", nameof(contentId));
    }
}
