using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class SqliteNuvioProfileSelectionStore(
    IDbContextFactory<LibraryDbContext> contexts,
    IOptions<NuvioOptions> options,
    CacheGenerationStore generations,
    LibraryProfileSelectionGate profileGate) : INuvioProfileSelectionStore
{
    public async Task<int?> GetSelectedProfileIndexAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var persisted = await db.ApplicationSettings.AsNoTracking()
            .Where(row => row.Id == 1)
            .Select(row => row.SelectedNuvioProfileIndex)
            .SingleOrDefaultAsync(cancellationToken);
        return persisted ?? options.Value.ProfileIndex;
    }

    public async Task SetSelectedProfileIndexAsync(int profileIndex, CancellationToken cancellationToken = default)
    {
        if (profileIndex <= 0) throw new ArgumentOutOfRangeException(nameof(profileIndex));
        await profileGate.WaitAsync(cancellationToken);
        try
        {
            await using (var readDb = await contexts.CreateDbContextAsync(cancellationToken))
            {
                var current = await readDb.ApplicationSettings.AsNoTracking()
                    .Where(item => item.Id == 1)
                    .Select(item => item.SelectedNuvioProfileIndex)
                    .SingleOrDefaultAsync(cancellationToken);
                if (current == profileIndex) return;
            }

            generations.Rotate(library: true, sources: false);

            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var row = await db.ApplicationSettings.SingleOrDefaultAsync(item => item.Id == 1, cancellationToken)
                ?? new ApplicationSettingsRow { Id = 1 };
            row.SelectedNuvioProfileIndex = profileIndex;
            if (db.Entry(row).State == EntityState.Detached) db.ApplicationSettings.Add(row);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            profileGate.Release();
        }
    }
}
