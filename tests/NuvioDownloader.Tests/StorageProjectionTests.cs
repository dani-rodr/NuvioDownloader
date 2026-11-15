using NuvioDownloader.Web;
using NuvioDownloader.Application.Movies;
using NuvioDownloader.Application.Storage;
using NuvioDownloader.Core.Downloads;

namespace NuvioDownloader.Tests;

public sealed class StorageProjectionTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData(DownloadStatus.NoSources, true)]
    [InlineData(DownloadStatus.Failed, true)]
    [InlineData(DownloadStatus.Cancelled, true)]
    [InlineData(DownloadStatus.Queued, false)]
    [InlineData(DownloadStatus.Paused, false)]
    [InlineData(DownloadStatus.Searching, false)]
    [InlineData(DownloadStatus.Downloading, false)]
    [InlineData(DownloadStatus.Copying, false)]
    [InlineData(DownloadStatus.Finishing, false)]
    public void DownloadEligibility_AllowsRetryableJobsAndRejectsActiveWork(DownloadStatus? status, bool expected) =>
        Assert.Equal(expected, BulkMovieEligibility.CanDownload(hasManagedFile: false, status));

    [Fact]
    public void DeleteEligibility_RequiresManagedFileAndNoConflictingActiveWork()
    {
        Assert.True(BulkMovieEligibility.CanDelete(hasManagedFile: true, DownloadStatus.Failed));
        Assert.False(BulkMovieEligibility.CanDelete(hasManagedFile: false, DownloadStatus.Failed));
        Assert.False(BulkMovieEligibility.CanDelete(hasManagedFile: true, DownloadStatus.Downloading));
    }

    [Theory]
    [InlineData(true, false, null, false, true)]
    [InlineData(true, false, DownloadStatus.Failed, false, true)]
    [InlineData(true, false, null, true, false)]
    [InlineData(true, false, DownloadStatus.NoSources, true, false)]
    [InlineData(true, false, DownloadStatus.Queued, false, false)]
    [InlineData(true, false, DownloadStatus.Downloading, false, false)]
    [InlineData(true, true, null, false, false)]
    [InlineData(false, false, null, false, false)]
    public void NotDownloadedFilter_ExcludesUnavailablePresentAndActiveMovies(
        bool isSaved, bool alreadyLocal, DownloadStatus? status, bool sourceUnavailable, bool expected) =>
        Assert.Equal(expected, BulkMovieEligibility.CanShowNotDownloaded(isSaved, alreadyLocal, status, sourceUnavailable));

    [Theory]
    [InlineData(true, false, DownloadStatus.NoSources, true, true)]
    [InlineData(true, false, null, true, true)]
    [InlineData(true, false, null, false, false)]
    [InlineData(true, false, DownloadStatus.Downloading, true, false)]
    [InlineData(true, true, DownloadStatus.NoSources, true, false)]
    [InlineData(false, false, DownloadStatus.NoSources, true, false)]
    public void UnavailableFilter_RequiresSavedMissingMovieAndUnavailableSource(
        bool isSaved, bool alreadyLocal, DownloadStatus? status, bool sourceUnavailable, bool expected) =>
        Assert.Equal(expected, BulkMovieEligibility.CanShowUnavailable(isSaved, alreadyLocal, status, sourceUnavailable));

    [Fact]
    public void Calculate_PrioritizesActiveDownloadsThenFitsNewestMoviesAndSkipsOversizedMovies()
    {
        var now = DateTimeOffset.UtcNow;
        var projection = StorageProjectionCalculator.Calculate(
            10_000, 6_000,
            [new("active", 1_200, 200), new("active", 1_200, 200)],
            [
                new("newest", now, 2_500),
                new("next", now.AddMinutes(-1), 2_000),
                new("older-small", now.AddMinutes(-2), 1_500),
                new("already-downloaded", now, 1_000, AlreadyOnDisk: true),
                new("active", now, 500),
                new("unknown", now.AddMinutes(-3), null)
            ],
            safetyReserveBytes: 1_000,
            stagingSharesMediaFilesystem: true);

        Assert.Equal(1_000, projection.ActiveDownloadBytes);
        Assert.Equal(6_000, projection.KnownMovieBytes);
        Assert.Equal(4_000, projection.FittingMovieBytes);
        Assert.Equal(2, projection.FitMovieCount);
        Assert.Equal(1, projection.UnfitKnownMovieCount);
        Assert.Equal(1, projection.UnknownEstimateCount);
        Assert.Equal(0, projection.UnknownActiveDownloadCount);
        Assert.Equal(4_000, projection.UsedBytes);
        Assert.InRange(projection.UsedPercent + projection.ActiveDownloadPercent + projection.FittingMoviesPercent, 0, 100);
    }

    [Fact]
    public void Calculate_DoesNotSubtractReceivedWhenStagingUsesSeparateFilesystem()
    {
        var projection = StorageProjectionCalculator.Calculate(
            10_000, 5_000,
            [new("queued", 3_000, 2_500)],
            [new("saved", DateTimeOffset.UtcNow, 1_000)],
            safetyReserveBytes: 500,
            stagingSharesMediaFilesystem: false);

        Assert.Equal(3_000, projection.ActiveDownloadBytes);
        Assert.Equal(1_000, projection.FittingMovieBytes);
        Assert.Equal(1, projection.FitMovieCount);
    }

    [Fact]
    public void Calculate_DoesNotClaimMoviesFitWhileAnActiveDownloadHasUnknownSize()
    {
        var projection = StorageProjectionCalculator.Calculate(
            10_000, 8_000,
            [new("active-unknown", null, 100)],
            [new("saved", DateTimeOffset.UtcNow, 1_000)],
            safetyReserveBytes: 500,
            stagingSharesMediaFilesystem: true);

        Assert.Equal(1, projection.UnknownActiveDownloadCount);
        Assert.Equal(0, projection.FitMovieCount);
        Assert.Equal(0, projection.FittingMovieBytes);
    }

    [Fact]
    public void Calculate_ReportsStaleAndUnknownSizesAndClampsOverCapacitySafely()
    {
        var projection = StorageProjectionCalculator.Calculate(
            100, 150,
            [new("negative", -5), new("oversized", long.MaxValue, long.MinValue)],
            [
                new("unknown", DateTimeOffset.UtcNow, null),
                new("stale", DateTimeOffset.UtcNow.AddDays(-1), 20, EstimateIsStale: true)
            ],
            safetyReserveBytes: 10,
            stagingSharesMediaFilesystem: true);

        Assert.Equal(0, projection.FittingMovieBytes);
        Assert.Equal(0, projection.FitMovieCount);
        Assert.Equal(1, projection.StaleEstimateCount);
        Assert.Equal(1, projection.UnknownEstimateCount);
        Assert.Equal(long.MaxValue, projection.ActiveDownloadBytes);
        Assert.Equal(1, projection.UnknownActiveDownloadCount);
        Assert.True(projection.ActiveDownloadsExceedAvailableSpace);
        Assert.InRange(projection.UsedPercent, 0, 100);
        Assert.InRange(projection.ActiveDownloadPercent, 0, 100);
        Assert.InRange(projection.FittingMoviesPercent, 0, 100);
        Assert.InRange(projection.UsedPercent + projection.ActiveDownloadPercent + projection.FittingMoviesPercent, 0, 100);
    }
}
