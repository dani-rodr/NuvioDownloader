using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Application.Movies;

namespace NuvioDownloader.Tests;

public sealed class BulkMovieBatchExecutorTests
{
    [Fact]
    public async Task ExecuteAsync_RevalidatesMixedTargetsAndUsesOnlyEligibleOperations()
    {
        var items = new Dictionary<string, BulkMovieTarget>
        {
            ["download"] = Target("download", hasManagedFile: false),
            ["delete"] = Target("delete", hasManagedFile: true),
            ["active"] = Target("active", hasManagedFile: false),
            ["already-local"] = Target("already-local", hasManagedFile: false) with { AlreadyLocal = true }
        };
        var statuses = new Dictionary<string, DownloadStatus?> { ["active"] = DownloadStatus.Downloading };
        var queued = new List<string>();
        var deleted = new List<string>();

        var result = await BulkMovieBatchExecutor.ExecuteAsync(
            ["download", "delete", "active", "already-local", "gone"], false, 0,
            id => items.GetValueOrDefault(id),
            id => statuses.GetValueOrDefault(id),
            (movie, _) => { queued.Add(movie.ContentId); return Task.CompletedTask; },
            (id, _) => { deleted.Add(id); return Task.CompletedTask; },
            CancellationToken.None);

        Assert.Equal(["download"], queued);
        Assert.Empty(deleted);
        Assert.Equal(["download"], result.SucceededContentIds);
        Assert.Equal(4, result.SkippedCount);
        Assert.Empty(result.Failures);
    }

    [Fact]
    public async Task ExecuteAsync_ContinuesIndependentFailuresAndReportsPartialSuccess()
    {
        var queued = new List<string>();
        var result = await BulkMovieBatchExecutor.ExecuteAsync(
            ["one", "two", "three"], false, 0,
            id => Target(id, hasManagedFile: false),
            _ => null,
            (movie, _) =>
            {
                if (movie.ContentId == "two") return Task.FromException(new HttpRequestException("synthetic failure"));
                queued.Add(movie.ContentId);
                return Task.CompletedTask;
            },
            (_, _) => Task.CompletedTask,
            CancellationToken.None);

        Assert.Equal(["one", "three"], queued);
        Assert.Equal(["one", "three"], result.SucceededContentIds);
        Assert.Single(result.Failures);
        Assert.Equal("two", result.Failures[0].ContentId);
        Assert.Equal(0, result.SkippedCount);
    }

    [Fact]
    public async Task ExecuteAsync_StopsAdmissionAfterSharedStorageFailure()
    {
        var queued = new List<string>();
        var result = await BulkMovieBatchExecutor.ExecuteAsync(
            ["one", "two", "three"], false, 1,
            id => Target(id, hasManagedFile: false),
            _ => null,
            (movie, _) =>
            {
                queued.Add(movie.ContentId);
                return movie.ContentId == "one" ? Task.FromException(new IOException("synthetic storage failure")) : Task.CompletedTask;
            },
            (_, _) => Task.CompletedTask,
            CancellationToken.None);

        Assert.Equal(["one"], queued);
        Assert.Empty(result.SucceededContentIds);
        Assert.Single(result.Failures);
        Assert.Equal(3, result.SkippedCount);
    }

    private static BulkMovieTarget Target(string id, bool hasManagedFile) => new(
        id,
        new SavedMovie(id, id, id, "2026", DateTimeOffset.UnixEpoch, null, null),
        hasManagedFile);
}
