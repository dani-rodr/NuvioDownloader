using Microsoft.EntityFrameworkCore;
using NuvioDownloader.Core.Abstractions;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class SqliteLibraryCheckPreferencesStore(
    IDbContextFactory<LibraryDbContext> contexts) : ILibraryCheckPreferencesStore
{
    public async Task<int> GetIntervalMinutesAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var preference = await db.Preferences.AsNoTracking().SingleAsync(item => item.Id == 1, cancellationToken);
        if (preference.SchemaVersion != 1 || preference.CheckIntervalMinutes is < 5 or > 1440)
        {
            throw new InvalidOperationException("The saved library-check schedule is invalid.");
        }
        return preference.CheckIntervalMinutes;
    }

    public async Task SetIntervalMinutesAsync(int minutes, CancellationToken cancellationToken = default)
    {
        if (minutes is < 5 or > 1440)
        {
            throw new ArgumentOutOfRangeException(nameof(minutes), "The library-check interval must be between 5 and 1440 minutes.");
        }

        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var preference = await db.Preferences.SingleAsync(item => item.Id == 1, cancellationToken);
        if (preference.SchemaVersion != 1)
        {
            throw new InvalidOperationException("The saved library-check schedule uses an unsupported version.");
        }
        preference.CheckIntervalMinutes = minutes;
        await db.SaveChangesAsync(cancellationToken);
    }
}
