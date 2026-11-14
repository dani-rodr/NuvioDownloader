using NuvioDownloader.Web;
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
    [InlineData(DownloadStatus.Validating, false)]
    public void DownloadEligibility_AllowsRetryableJobsAndRejectsActiveWork(DownloadStatus? status, bool expected) =>
        Assert.Equal(expected, BulkMovieEligibility.CanDownload(hasManagedFile: false, status));

    [Fact]
    public void DeleteEligibility_RequiresManagedFileAndNoConflictingActiveWork()
    {
        Assert.True(BulkMovieEligibility.CanDelete(hasManagedFile: true, DownloadStatus.Failed));
        Assert.False(BulkMovieEligibility.CanDelete(hasManagedFile: false, DownloadStatus.Failed));
        Assert.False(BulkMovieEligibility.CanDelete(hasManagedFile: true, DownloadStatus.Downloading));
    }

    [Fact]
    public void Calculate_SeparatesDemand_DeduplicatesAndSubtractsReceivedOnSharedFilesystem()
    {
        var projection = StorageProjectionCalculator.Calculate(
            1_000, 400,
            [new("queued", 300, 100), new("queued", 300, 100), new("unknown-queue", null)],
            [new("queued", 300), new("selected", 250)],
            stagingSharesMediaFilesystem: true);

        Assert.Equal(200, projection.QueuedBytes);
        Assert.Equal(250, projection.SelectedBytes);
        Assert.Equal(1, projection.UnknownQueuedCount);
        Assert.Equal(0, projection.UnknownSelectedCount);
        Assert.True(projection.OverCapacity);
        Assert.Equal(600, projection.UsedBytes);
        Assert.Equal(0, projection.ProjectedFreeBytes);
        Assert.Equal(100, projection.UsedPercent + projection.QueuedPercent + projection.SelectedPercent + projection.AvailablePercent);
    }

    [Fact]
    public void Calculate_DoesNotSubtractReceivedOnSeparateStagingFilesystem()
    {
        var projection = StorageProjectionCalculator.Calculate(
            10_000, 5_000,
            [new("queued", 3_000, 2_500)],
            [],
            stagingSharesMediaFilesystem: false);

        Assert.Equal(3_000, projection.QueuedBytes);
        Assert.False(projection.OverCapacity);
        Assert.Equal(2_000, projection.ProjectedFreeBytes);
    }

    [Fact]
    public void Calculate_ReportsUnknownAndClampsNegativeAndOversizedValuesSafely()
    {
        var projection = StorageProjectionCalculator.Calculate(
            100, 150,
            [new("negative", -5), new("oversized", long.MaxValue, long.MinValue)],
            [new("unknown", null)],
            stagingSharesMediaFilesystem: true);

        Assert.Equal(0, projection.ProjectedFreeBytes);
        Assert.Equal(long.MaxValue, projection.QueuedBytes);
        Assert.Equal(1, projection.UnknownQueuedCount);
        Assert.Equal(1, projection.UnknownSelectedCount);
        Assert.True(projection.OverCapacity);
        Assert.InRange(projection.UsedPercent, 0, 100);
        Assert.InRange(projection.QueuedPercent, 0, 100);
        Assert.InRange(projection.SelectedPercent, 0, 100);
        Assert.InRange(projection.AvailablePercent, 0, 100);
        Assert.InRange(projection.UsedPercent + projection.QueuedPercent + projection.SelectedPercent + projection.AvailablePercent, 0, 100);
    }
}
