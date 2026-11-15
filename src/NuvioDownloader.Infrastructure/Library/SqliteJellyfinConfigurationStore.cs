using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Jellyfin;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class SqliteJellyfinConfigurationStore(
    IDbContextFactory<LibraryDbContext> contexts,
    IDataProtectionProvider protectionProvider,
    IOptions<JellyfinOptions> legacyOptions,
    CacheGenerationStore generations,
    TimeProvider clock) : IJellyfinConfigurationStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IDataProtector _protector = protectionProvider.CreateProtector("NuvioDownloader.Integrations.Jellyfin.Configuration.v1");
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<JellyfinConfigurationSnapshot> GetActiveAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var state = await EnsureStateAsync(db, cancellationToken);
            var row = await db.JellyfinConfiguration.AsNoTracking().SingleOrDefaultAsync(item => item.Id == 1, cancellationToken);
            JellyfinServerConfiguration? active = null;
            if (row is not null)
            {
                try { active = Unprotect(row.EncryptedPayload); }
                catch (Exception exception) when (exception is CryptographicException or JsonException or ArgumentException)
                {
                    return new(null, state.Generation, true, false, "configuration-unreadable");
                }
            }
            else if (state.LegacyImportCompletedAt is null && generations.IsJellyfinTrusted
                     && !string.IsNullOrWhiteSpace(legacyOptions.Value.BaseUrl)
                     && !string.IsNullOrWhiteSpace(legacyOptions.Value.ApiKey))
            {
                active = new JellyfinServerConfiguration(legacyOptions.Value.BaseUrl, legacyOptions.Value.ApiKey);
            }

            var isPendingLegacy = state.LegacyImportCompletedAt is null && !generations.IsJellyfinTrusted;
            return new(active, state.Generation, state.LegacyImportCompletedAt is not null, isPendingLegacy);
        }
        finally { _gate.Release(); }
    }

    public async Task<JellyfinConfigurationStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var snapshot = await GetActiveAsync(cancellationToken);
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var row = await db.JellyfinConfiguration.AsNoTracking().AnyAsync(item => item.Id == 1, cancellationToken);
            var legacyAvailable = !snapshot.LegacyImportCompleted
                && !string.IsNullOrWhiteSpace(legacyOptions.Value.BaseUrl)
                && !string.IsNullOrWhiteSpace(legacyOptions.Value.ApiKey);
            return new(snapshot.Configuration is not null, row, legacyAvailable, snapshot.LegacyImportCompleted,
                snapshot.IsAwaitingLegacyAcknowledgment, snapshot.SafeError);
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        { return new(false, true, false, true, false, "configuration-unreadable"); }
    }

    public Task SaveAsync(JellyfinServerConfiguration configuration, CancellationToken cancellationToken = default) =>
        WriteAsync(Validate(configuration), requireLegacySource: false, cancellationToken);

    public async Task ImportLegacyAsync(CancellationToken cancellationToken = default)
    {
        var configuration = Validate(new JellyfinServerConfiguration(legacyOptions.Value.BaseUrl, legacyOptions.Value.ApiKey));
        await WriteAsync(configuration, requireLegacySource: true, cancellationToken);
    }

    public Task ClearAsync(CancellationToken cancellationToken = default) =>
        WriteAsync(null, requireLegacySource: false, cancellationToken);

    private async Task WriteAsync(JellyfinServerConfiguration? configuration, bool requireLegacySource, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!generations.IsJellyfinTrusted)
                throw new InvalidOperationException("A previous Jellyfin credential change is still awaiting its exact helper acknowledgment.");

            var encryptedPayload = configuration is null ? null : Protect(configuration);
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var state = await EnsureStateAsync(db, cancellationToken);
            if (requireLegacySource && state.LegacyImportCompletedAt is not null)
                throw new InvalidOperationException("Legacy Jellyfin configuration was already imported; use the database-backed settings fields instead.");
            if (requireLegacySource && (string.IsNullOrWhiteSpace(legacyOptions.Value.BaseUrl)
                || string.IsNullOrWhiteSpace(legacyOptions.Value.ApiKey)))
                throw new InvalidOperationException("No complete legacy Jellyfin configuration is available to import.");

            var row = await db.JellyfinConfiguration.SingleOrDefaultAsync(item => item.Id == 1, cancellationToken);
            if (encryptedPayload is null)
            {
                if (row is not null) db.JellyfinConfiguration.Remove(row);
            }
            else if (row is null)
            {
                db.JellyfinConfiguration.Add(new JellyfinConfigurationRow
                {
                    Id = 1, EncryptedPayload = encryptedPayload, UpdatedAt = clock.GetUtcNow()
                });
            }
            else
            {
                row.EncryptedPayload = encryptedPayload;
                row.UpdatedAt = clock.GetUtcNow();
            }

            state.Generation = Guid.NewGuid().ToString("N");
            state.LegacyImportCompletedAt ??= clock.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally { _gate.Release(); }
    }

    private async Task<JellyfinConfigurationStateRow> EnsureStateAsync(LibraryDbContext db, CancellationToken cancellationToken)
    {
        var state = await db.JellyfinConfigurationState.SingleOrDefaultAsync(item => item.Id == 1, cancellationToken);
        if (state is null)
            throw new InvalidOperationException("Jellyfin configuration state is missing or corrupt. Operator recovery is required; legacy settings will not be re-imported automatically.");
        if (state.Generation == "legacy")
        {
            state.Generation = generations.Current.JellyfinGeneration;
            await db.SaveChangesAsync(cancellationToken);
        }
        return state;
    }

    private byte[] Protect(JellyfinServerConfiguration configuration)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(configuration, JsonOptions);
        if (plaintext.Length > 8192) throw new ArgumentException("The Jellyfin configuration exceeds its size limit.");
        return _protector.Protect(plaintext);
    }

    private JellyfinServerConfiguration Unprotect(byte[] payload)
    {
        if (payload.Length is <= 0 or > 16384) throw new CryptographicException("Encrypted configuration payload is invalid.");
        var plaintext = _protector.Unprotect(payload);
        var configuration = JsonSerializer.Deserialize<JellyfinServerConfiguration>(plaintext, JsonOptions)
            ?? throw new CryptographicException("Encrypted configuration payload is invalid.");
        return Validate(configuration);
    }

    public static JellyfinServerConfiguration Validate(JellyfinServerConfiguration configuration)
    {
        if (configuration.BaseUrl is null || configuration.ApiKey is null
            || configuration.BaseUrl.Length is < 1 or > 2048 || configuration.BaseUrl != configuration.BaseUrl.Trim()
            || !Uri.TryCreate(configuration.BaseUrl, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment) || uri.AbsolutePath != "/")
            throw new ArgumentException("Enter a Jellyfin server root URL using HTTP or HTTPS, without credentials, query, or path.");
        if (configuration.ApiKey.Length is < 1 or > 4096 || configuration.ApiKey != configuration.ApiKey.Trim()
            || configuration.ApiKey.Any(char.IsControl))
            throw new ArgumentException("Enter a valid Jellyfin API key without leading or trailing whitespace.");
        return configuration;
    }
}
