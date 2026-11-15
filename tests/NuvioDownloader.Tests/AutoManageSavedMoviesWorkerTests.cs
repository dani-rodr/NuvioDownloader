using Microsoft.Extensions.Logging.Abstractions;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Jellyfin;
using NuvioDownloader.Core.Logging;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Core.Settings;
using NuvioDownloader.Core.Storage;
using NuvioDownloader.Infrastructure.Library;

namespace NuvioDownloader.Tests;

public sealed class AutoManageSavedMoviesWorkerTests
{
    [Fact]
    public async Task ReconcileAsync_QueuesExistingSavesAndDeletesAnyManagedFileAfterTwoAbsentSnapshots()
    {
        var root = Path.Combine(Path.GetTempPath(), "nuvio-auto-manage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var timestamp = DateTimeOffset.UtcNow;
            var unsaved = Movie("tt0000001", timestamp.AddDays(-2));
            var newlySaved = Movie("tt0000002", timestamp.AddDays(-1));
            var alreadySaved = Movie("tt0000003", timestamp.AddDays(-3));
            var settings = new FakeSettingsStore { Enabled = true };
            var library = new FakeLibrary { Snapshot = Snapshot([unsaved, alreadySaved], timestamp) };
            var downloads = new FakeDownloads();
            var storage = new FakeStorage
            {
                Files = [new ManagedMovieFile(unsaved.ContentId, "Old manual", "old.mkv", Path.Combine(root, "old.mkv"), 100,
                    timestamp.AddDays(-3), DateTime.UtcNow)]
            };
            var worker = CreateWorker(root, library, settings, downloads, storage, new FakeJellyfin());

            await worker.ReconcileAsync(CancellationToken.None); // enabling/recovery queues all existing saved movies
            Assert.Equal([alreadySaved.ContentId], downloads.Queued.Select(movie => movie.ContentId));

            library.Snapshot = Snapshot([unsaved, alreadySaved, newlySaved], timestamp.AddMinutes(1));
            await worker.ReconcileAsync(CancellationToken.None);
            Assert.Equal(new[] { alreadySaved.ContentId, newlySaved.ContentId }, downloads.Queued.Select(movie => movie.ContentId));

            library.Snapshot = Snapshot([alreadySaved, newlySaved], timestamp.AddMinutes(2));
            await worker.ReconcileAsync(CancellationToken.None);
            Assert.Equal(0, storage.DeleteCount);

            library.Snapshot = Snapshot([alreadySaved, newlySaved], timestamp.AddMinutes(3));
            await worker.ReconcileAsync(CancellationToken.None);
            Assert.Equal(1, storage.DeleteCount);
            Assert.Contains(unsaved.ContentId, downloads.Cancelled);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ReconcileAsync_SkipsMovieWithKnownNoSources()
    {
        var root = Path.Combine(Path.GetTempPath(), "nuvio-auto-unavailable-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var saved = Movie("tt1000001", now.AddDays(-1));
            var unavailable = Movie("tt1000002", now);
            var checks = new FakeSourceChecks();
            checks.Checks[saved.ContentId] = new InitialSourceCheck(saved.ContentId,
                InitialSourceCheckStatus.NoSources, null, now.AddMinutes(-1), 1, now.AddMinutes(5));
            checks.Checks[unavailable.ContentId] = new InitialSourceCheck(unavailable.ContentId,
                InitialSourceCheckStatus.NoSources, null, now.AddMinutes(-1), 1, now.AddMinutes(5));
            var library = new FakeLibrary { Snapshot = Snapshot([saved], now) };
            var downloads = new FakeDownloads();
            var worker = CreateWorker(root, library, new FakeSettingsStore { Enabled = true }, downloads,
                new FakeStorage(), new FakeJellyfin(), checks);

            await worker.ReconcileAsync(CancellationToken.None);
            library.Snapshot = Snapshot([saved, unavailable], now.AddMinutes(1));
            await worker.ReconcileAsync(CancellationToken.None);

            Assert.Empty(downloads.Queued);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ReconcileAsync_QueuesAllSavedMoviesAfterRestart()
    {
        var root = Path.Combine(Path.GetTempPath(), "nuvio-auto-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var enabledAt = DateTimeOffset.UtcNow.AddHours(-1);
            var oldSave = Movie("tt2000001", enabledAt.AddDays(-2)) with { FirstSeenAt = enabledAt.AddDays(-1) };
            var newSave = Movie("tt2000002", enabledAt.AddMinutes(1)) with { FirstSeenAt = enabledAt.AddMinutes(2) };
            var settings = new FakeSettingsStore { Enabled = true, EnabledAt = enabledAt };
            var downloads = new FakeDownloads();
            var worker = CreateWorker(root, new FakeLibrary { Snapshot = Snapshot([oldSave, newSave], DateTimeOffset.UtcNow) },
                settings, downloads, new FakeStorage(), new FakeJellyfin());

            await worker.ReconcileAsync(CancellationToken.None);

            Assert.Equal(new[] { oldSave.ContentId, newSave.ContentId }, downloads.Queued.Select(movie => movie.ContentId).Order(StringComparer.Ordinal));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ReconcileAsync_DoesNotRequeuePersistentlySuppressedEvictedMovie()
    {
        var root = Path.Combine(Path.GetTempPath(), "nuvio-auto-evicted-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var enabledAt = DateTimeOffset.UtcNow.AddHours(-1);
            var evicted = Movie("tt3000001", enabledAt.AddMinutes(1)) with { FirstSeenAt = enabledAt.AddMinutes(2) };
            var settings = new FakeSettingsStore { Enabled = true, EnabledAt = enabledAt };
            var downloads = new FakeDownloads();
            var suppressions = new FakeSuppressions();
            await suppressions.SuppressAsync(evicted.ContentId, "Evicted");
            var worker = CreateWorker(root, new FakeLibrary { Snapshot = Snapshot([evicted], DateTimeOffset.UtcNow) },
                settings, downloads, new FakeStorage(), new FakeJellyfin(), suppressions: suppressions);

            await worker.ReconcileAsync(CancellationToken.None);

            Assert.Empty(downloads.Queued);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static AutoManageSavedMoviesWorker CreateWorker(string root, FakeLibrary library, FakeSettingsStore settings,
        FakeDownloads downloads, FakeStorage storage, FakeJellyfin jellyfin, FakeSourceChecks? sourceChecks = null,
        FakeSuppressions? suppressions = null)
    {
        var generations = new CacheGenerationStore(root, "profile", "source");
        settings.ProfileGeneration ??= generations.Current.ProfileGeneration;
        return new AutoManageSavedMoviesWorker(library, settings, downloads, storage, sourceChecks ?? new FakeSourceChecks(), suppressions ?? new FakeSuppressions(),
            jellyfin, new FakeEventLog(), generations, TimeProvider.System, NullLogger<AutoManageSavedMoviesWorker>.Instance);
    }

    private static SavedMovie Movie(string id, DateTimeOffset addedAt) => new(id, id, id, "2024", addedAt, null, null);
    private static LibrarySnapshot Snapshot(IReadOnlyList<SavedMovie> movies, DateTimeOffset checkedAt) =>
        new(movies, new LibraryCheckStatus(true, false, checkedAt, checkedAt, movies.Count, null));

    private sealed class FakeSettingsStore : IApplicationSettingsStore
    {
        public bool Enabled { get; set; }
        public DateTimeOffset? EnabledAt { get; set; }
        public string? ProfileGeneration { get; set; }
        public Task<ApplicationSettingsReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ApplicationSettingsReadResult(new ApplicationSettings(AutoManageSavedMovies: Enabled,
                AutoManageEnabledAt: EnabledAt, AutoManageProfileGeneration: ProfileGeneration), false));
        public Task SaveAsync(ApplicationSettings settings, CancellationToken cancellationToken = default)
        { Enabled = settings.AutoManageSavedMovies; return Task.CompletedTask; }
    }

    private sealed class FakeLibrary : ILibrarySnapshotStore
    {
        public LibrarySnapshot Snapshot { get; set; } = new([], new LibraryCheckStatus(false, false, null, null, null, null));
        public Task<LibrarySnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default) => Task.FromResult(Snapshot);
        public Task<LibraryCheckStatus> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(Snapshot.Status);
        public Task<LibraryCheckStatus> RunCheckAsync(string trigger, CancellationToken cancellationToken = default) => Task.FromResult(Snapshot.Status);
        public Task AdmitSavedMovieAsync(string contentId, Func<CancellationToken, Task> admission, CancellationToken cancellationToken = default) => admission(cancellationToken);
    }

    private sealed class FakeDownloads : IDownloadCoordinator
    {
        public List<SavedMovie> Queued { get; } = [];
        public List<string> Cancelled { get; } = [];
        public Task QueueAsync(SavedMovie movie, CancellationToken cancellationToken = default) { Queued.Add(movie); return Task.CompletedTask; }
        public Task QueueAutomaticallyAsync(SavedMovie movie, CancellationToken cancellationToken = default) { Queued.Add(movie); return Task.CompletedTask; }
        public Task CancelAsync(string contentId, CancellationToken cancellationToken = default) { Cancelled.Add(contentId); return Task.CompletedTask; }
        public Task CancelAutomaticallyAsync(string contentId, CancellationToken cancellationToken = default) { Cancelled.Add(contentId); return Task.CompletedTask; }
        public IReadOnlyList<DownloadJobSnapshot> GetJobs() => [];
    }

    private sealed class FakeSourceChecks : ISourceSizeEstimateStore
    {
        public Dictionary<string, InitialSourceCheck> Checks { get; } = new(StringComparer.OrdinalIgnoreCase);
        public SourceEstimateContext CaptureContext() => new("profile", "source");
        public bool IsCurrent(SourceEstimateContext context) => true;
        public Task<SourceSizeEstimate?> GetFreshAsync(string contentId, SourceEstimateContext context, CancellationToken cancellationToken = default) => Task.FromResult<SourceSizeEstimate?>(null);
        public Task<IReadOnlyDictionary<string, SourceSizeEstimate>> GetFreshBatchAsync(IReadOnlyCollection<string> contentIds, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyDictionary<string, SourceSizeEstimate>>(new Dictionary<string, SourceSizeEstimate>());
        public Task SaveAsync(SourceSizeEstimate estimate, SourceEstimateContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyDictionary<string, InitialSourceCheck>> GetInitialChecksAsync(IReadOnlyCollection<string> contentIds, SourceEstimateContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, InitialSourceCheck>>(Checks.Where(pair => contentIds.Contains(pair.Key, StringComparer.OrdinalIgnoreCase)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase));
        public Task SaveInitialCheckAsync(InitialSourceCheck check, SourceEstimateContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ClearInitialCheckAsync(string contentId, SourceEstimateContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeSuppressions : IAutoManageSuppressionStore
    {
        private readonly HashSet<string> _suppressed = new(StringComparer.OrdinalIgnoreCase);
        public Task<IReadOnlySet<string>> GetSuppressedAsync(IReadOnlyCollection<string> contentIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(contentIds.Where(_suppressed.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase));
        public Task SuppressAsync(string contentId, string reason, CancellationToken cancellationToken = default)
        { _suppressed.Add(contentId); return Task.CompletedTask; }
        public Task ClearAsync(string contentId, CancellationToken cancellationToken = default)
        { _suppressed.Remove(contentId); return Task.CompletedTask; }
    }

    private sealed class FakeStorage : IManagedMovieStorage
    {
        public IReadOnlyList<ManagedMovieFile> Files { get; set; } = [];
        public int DeleteCount { get; private set; }
        public Task<StorageSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new StorageSnapshot("/media", 1000, 1000, 0, Files.Count, 1000, 1000, true));
        public Task<IReadOnlyList<ManagedMovieFile>> GetManagedMoviesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Files);
        public Task SetAutoManageMissingPollsAsync(string contentId, int missingPolls, CancellationToken cancellationToken = default)
        { Files = Files.Select(item => item.ContentId == contentId ? item with { AutoManageMissingPolls = missingPolls } : item).ToArray(); return Task.CompletedTask; }
        public string CreateStagingPath(string contentId) => contentId + ".partial";
        public Task<ManagedMovieFile> PublishAsync(SavedMovie movie, DownloadCandidate candidate, string stagingPath, long sizeBytes, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteManagedMovieAsync(string contentId, CancellationToken cancellationToken = default)
        { DeleteCount++; Files = Files.Where(item => item.ContentId != contentId).ToArray(); return Task.CompletedTask; }
    }

    private sealed class FakeJellyfin : IJellyfinLibrary
    {
        public Task<IReadOnlyList<JellyfinMovie>> GetMoviesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<JellyfinMovie>>([]);
        public Task<JellyfinSyncStatus> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(new JellyfinSyncStatus(false, false, false, null, null, null, 0));
        public Task<JellyfinSyncResult> SyncAsync(CancellationToken cancellationToken = default) => Task.FromResult(new JellyfinSyncResult(true, 0, null, DateTimeOffset.UtcNow));
        public Task<JellyfinSyncResult> ScanAndSyncAsync(CancellationToken cancellationToken = default) => SyncAsync(cancellationToken);
        public Task MarkLocallyDeletedAsync(string itemId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<JellyfinConnectionResult> TestConnectionAsync(CancellationToken cancellationToken = default) => Task.FromResult(new JellyfinConnectionResult(true, null));
        public Task NotifyMovieCreatedAsync(string managedPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<JellyfinImageResult?> GetPrimaryImageAsync(string itemId, CancellationToken cancellationToken = default) => Task.FromResult<JellyfinImageResult?>(null);
    }

    private sealed class FakeEventLog : IApplicationEventLog
    {
        public Task WriteAsync(string severity, string code, string message, string? contentId = null, string? movieTitle = null, string? correlationId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<ApplicationEvent>> ReadRecentAsync(int count = 200, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ApplicationEvent>>([]);
    }
}
