namespace NuvioDownloader.Infrastructure.Configuration;

public sealed class MediaOptions
{
    public string MediaRoot { get; set; } = "./data/media/movies";
    public string StagingRoot { get; set; } = "./data/staging";
    public string StateRoot { get; set; } = "./data/state";
    public long MinimumFreeSpaceBytes { get; set; } = 2L * 1024 * 1024 * 1024;
    public long MaximumDownloadBytes { get; set; } = 100L * 1024 * 1024 * 1024;
    public string FfprobePath { get; set; } = "ffprobe";
    public bool RequireStorageMarkers { get; set; }
    public string StorageId { get; set; } = string.Empty;
}
