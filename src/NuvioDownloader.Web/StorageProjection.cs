namespace NuvioDownloader.Web;

public sealed record ProjectionDemand(string ContentId, long? TotalBytes, long BytesReceived = 0);

public sealed record StorageProjection(
    long UsedBytes,
    long QueuedBytes,
    long SelectedBytes,
    long ProjectedFreeBytes,
    int UnknownQueuedCount,
    int UnknownSelectedCount,
    bool OverCapacity,
    double UsedPercent,
    double QueuedPercent,
    double SelectedPercent,
    double AvailablePercent);

public static class StorageProjectionCalculator
{
    public static StorageProjection Calculate(
        long totalBytes,
        long availableBytes,
        IEnumerable<ProjectionDemand> queued,
        IEnumerable<ProjectionDemand> selected,
        bool stagingSharesMediaFilesystem)
    {
        totalBytes = Math.Max(0, totalBytes);
        availableBytes = Math.Clamp(availableBytes, 0, totalBytes);
        var queuedById = queued
            .Where(item => !string.IsNullOrWhiteSpace(item.ContentId))
            .GroupBy(item => item.ContentId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        var queuedIds = queuedById.Select(item => item.ContentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selectedOnly = selected
            .Where(item => !string.IsNullOrWhiteSpace(item.ContentId) && !queuedIds.Contains(item.ContentId))
            .GroupBy(item => item.ContentId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();

        var queuedEstimate = SumDemand(queuedById, stagingSharesMediaFilesystem);
        var selectedEstimate = SumDemand(selectedOnly, subtractReceived: false);
        var used = totalBytes - availableBytes;
        var knownDemand = SaturatingAdd(queuedEstimate.Bytes, selectedEstimate.Bytes);
        var projectedFree = knownDemand >= availableBytes ? 0 : availableBytes - knownDemand;
        var queuedVisible = Math.Min(queuedEstimate.Bytes, availableBytes);
        var remainingAfterQueued = availableBytes - queuedVisible;
        var selectedVisible = Math.Min(selectedEstimate.Bytes, remainingAfterQueued);
        var scale = (double)totalBytes;
        double Percent(long value) => scale <= 0 ? 0 : Math.Clamp(value * 100d / scale, 0, 100);

        return new StorageProjection(
            used,
            queuedEstimate.Bytes,
            selectedEstimate.Bytes,
            projectedFree,
            queuedEstimate.Unknown,
            selectedEstimate.Unknown,
            knownDemand > availableBytes,
            Percent(used),
            Percent(queuedVisible),
            Percent(selectedVisible),
            Percent(projectedFree));
    }

    private static (long Bytes, int Unknown) SumDemand(IEnumerable<ProjectionDemand> demands, bool subtractReceived)
    {
        long total = 0;
        var unknown = 0;
        foreach (var item in demands)
        {
            if (item.TotalBytes is not long size || size < 0)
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
