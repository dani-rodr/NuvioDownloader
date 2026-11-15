namespace NuvioDownloader.Application.Storage;

public sealed record ProjectionDemand(string ContentId, long? TotalBytes, long BytesReceived = 0);

public sealed record SavedMovieProjectionDemand(
    string ContentId,
    DateTimeOffset AddedAt,
    long? EstimatedBytes,
    bool AlreadyOnDisk = false,
    bool EstimateIsStale = false);

public sealed record StorageProjection(
    long UsedBytes,
    long ActiveDownloadBytes,
    long FittingMovieBytes,
    long KnownMovieBytes,
    long SafetyReserveBytes,
    int FitMovieCount,
    int KnownMovieCount,
    int UnfitKnownMovieCount,
    int UnknownEstimateCount,
    int StaleEstimateCount,
    int UnknownActiveDownloadCount,
    bool ActiveDownloadsExceedAvailableSpace,
    double UsedPercent,
    double ActiveDownloadPercent,
    double FittingMoviesPercent);

public static class StorageProjectionCalculator
{
    public static StorageProjection Calculate(
        long totalBytes,
        long availableBytes,
        IEnumerable<ProjectionDemand> activeDownloads,
        IEnumerable<SavedMovieProjectionDemand> savedMovies,
        long safetyReserveBytes,
        bool stagingSharesMediaFilesystem)
    {
        totalBytes = Math.Max(0, totalBytes);
        availableBytes = Math.Clamp(availableBytes, 0, totalBytes);
        safetyReserveBytes = Math.Max(0, safetyReserveBytes);

        var activeById = activeDownloads
            .Where(item => !string.IsNullOrWhiteSpace(item.ContentId))
            .GroupBy(item => item.ContentId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        var activeIds = activeById.Select(item => item.ContentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var activeEstimate = SumActiveDownloads(activeById, stagingSharesMediaFilesystem);

        var candidates = savedMovies
            .Where(item => !string.IsNullOrWhiteSpace(item.ContentId)
                && !item.AlreadyOnDisk
                && !activeIds.Contains(item.ContentId))
            .GroupBy(item => item.ContentId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        var known = candidates
            .Where(item => item.EstimatedBytes is > 0)
            .OrderByDescending(item => item.AddedAt)
            .ThenBy(item => item.ContentId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var unknownCount = candidates.Length - known.Length;
        var staleCount = known.Count(item => item.EstimateIsStale);
        var knownBytes = known.Aggregate(0L, (sum, item) => SaturatingAdd(sum, item.EstimatedBytes!.Value));

        var afterActiveDownloads = activeEstimate.Bytes >= availableBytes ? 0 : availableBytes - activeEstimate.Bytes;
        var remaining = activeEstimate.Unknown > 0 || safetyReserveBytes >= afterActiveDownloads
            ? 0
            : afterActiveDownloads - safetyReserveBytes;
        long fittingBytes = 0;
        var fitCount = 0;
        foreach (var movie in known)
        {
            var size = movie.EstimatedBytes!.Value;
            if (size > remaining) continue;
            remaining -= size;
            fittingBytes = SaturatingAdd(fittingBytes, size);
            fitCount++;
        }

        var usedBytes = totalBytes - availableBytes;
        var activeVisibleBytes = Math.Min(activeEstimate.Bytes, availableBytes);
        double Percent(long value) => totalBytes <= 0 ? 0 : Math.Clamp(value * 100d / totalBytes, 0, 100);

        return new StorageProjection(
            usedBytes,
            activeEstimate.Bytes,
            fittingBytes,
            knownBytes,
            safetyReserveBytes,
            fitCount,
            known.Length,
            known.Length - fitCount,
            unknownCount,
            staleCount,
            activeEstimate.Unknown,
            activeEstimate.Bytes > availableBytes,
            Percent(usedBytes),
            Percent(activeVisibleBytes),
            Percent(fittingBytes));
    }

    private static (long Bytes, int Unknown) SumActiveDownloads(IEnumerable<ProjectionDemand> downloads, bool subtractReceived)
    {
        long total = 0;
        var unknown = 0;
        foreach (var item in downloads)
        {
            if (item.TotalBytes is not long size || size <= 0)
            {
                unknown++;
                continue;
            }

            var remaining = subtractReceived ? Math.Max(0, size - Math.Max(0, item.BytesReceived)) : size;
            total = SaturatingAdd(total, remaining);
        }
        return (total, unknown);
    }

    private static long SaturatingAdd(long left, long right) =>
        right > long.MaxValue - left ? long.MaxValue : left + right;
}
