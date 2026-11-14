using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using NuvioDownloader.Core.Logging;

namespace NuvioDownloader.Infrastructure.Logging;

public sealed class JsonlApplicationEventLog : IApplicationEventLog
{
    private const long MaximumFileBytes = 10 * 1024 * 1024;
    private const int RetainedFiles = 5;
    private const int MaximumReadCount = 500;
    private static readonly Regex SensitiveUrl = new(@"(?<url>https?://[^\s<>]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SensitiveAssignment = new(@"(?<key>api[_-]?key|password|token|authorization)(?<separator>=|:)(?<value>[^\s,;]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex BearerToken = new(@"(?<scheme>Bearer|Basic) (?<value>[A-Za-z0-9._~+/-]+=*)", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _directory;
    private readonly ILogger<JsonlApplicationEventLog> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonlApplicationEventLog(string stateRoot, ILogger<JsonlApplicationEventLog> logger)
    {
        _directory = Path.Combine(Path.GetFullPath(stateRoot), "logs");
        _logger = logger;
        Directory.CreateDirectory(_directory);
        RestrictPermissions(_directory, isDirectory: true);
    }

    public async Task WriteAsync(
        string severity,
        string code,
        string message,
        string? contentId = null,
        string? movieTitle = null,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        var entry = new ApplicationEvent(
            DateTimeOffset.UtcNow,
            Normalize(severity, 16),
            Normalize(code, 80),
            Normalize(message, 500),
            NormalizeOptional(contentId, 120),
            NormalizeOptional(movieTitle, 200),
            NormalizeOptional(correlationId, 120));

        try
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                var path = GetActivePath();
                var serialized = JsonSerializer.Serialize(entry, JsonOptions) + "\n";
                var bytes = System.Text.Encoding.UTF8.GetBytes(serialized);
                if (File.Exists(path) && new FileInfo(path).Length + bytes.Length > MaximumFileBytes)
                {
                    RotateFiles();
                    path = GetActivePath();
                }

                var needsLineBreak = false;
                if (File.Exists(path))
                {
                    await using var inspect = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, useAsync: true);
                    if (inspect.Length > 0)
                    {
                        inspect.Seek(-1, SeekOrigin.End);
                        needsLineBreak = inspect.ReadByte() != (byte)'\n';
                    }
                }

                await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, useAsync: true);
                RestrictPermissions(path, isDirectory: false);
                if (needsLineBreak)
                {
                    await stream.WriteAsync("\n"u8.ToArray(), cancellationToken);
                }
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                TrimFiles();
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning("Application event log write failed; persistent logging is unavailable.");
        }
    }

    public async Task<IReadOnlyList<ApplicationEvent>> ReadRecentAsync(int count = 200, CancellationToken cancellationToken = default)
    {
        count = Math.Clamp(count, 1, MaximumReadCount);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var result = new List<ApplicationEvent>(count);
            foreach (var path in EnumerateFilesNewestFirst().Reverse())
            {
                if (!File.Exists(path))
                {
                    continue;
                }

                foreach (var line in await File.ReadAllLinesAsync(path, cancellationToken))
                {
                    try
                    {
                        var entry = JsonSerializer.Deserialize<ApplicationEvent>(line, JsonOptions);
                        if (entry is not null)
                        {
                            result.Add(entry);
                            if (result.Count > count)
                            {
                                result.RemoveAt(0);
                            }
                        }
                    }
                    catch (JsonException)
                    {
                        // Ignore an incomplete/corrupt line; later records remain readable.
                    }
                }
            }

            result.Reverse();
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private string GetActivePath() => Path.Combine(_directory, "events.jsonl");

    private IEnumerable<string> EnumerateFilesNewestFirst() =>
        Directory.EnumerateFiles(_directory, "events*.jsonl")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Take(RetainedFiles);

    private void RotateFiles()
    {
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff");
        File.Move(GetActivePath(), Path.Combine(_directory, $"events-{timestamp}.jsonl"), overwrite: true);
    }

    private void TrimFiles()
    {
        foreach (var oldFile in Directory.EnumerateFiles(_directory, "events*.jsonl")
                     .OrderByDescending(File.GetLastWriteTimeUtc)
                     .Skip(RetainedFiles))
        {
            File.Delete(oldFile);
        }
    }

    private static string Normalize(string value, int maximumLength)
    {
        var safe = new string((value ?? string.Empty).Where(character => !char.IsControl(character)).ToArray());
        safe = SensitiveUrl.Replace(safe, "[redacted-url]");
        safe = SensitiveAssignment.Replace(safe, match => $"{match.Groups["key"].Value}{match.Groups["separator"].Value}[redacted]");
        safe = BearerToken.Replace(safe, match => $"{match.Groups["scheme"].Value} [redacted]");
        return safe.Length <= maximumLength ? safe : safe[..maximumLength];
    }

    private static string? NormalizeOptional(string? value, int maximumLength) =>
        string.IsNullOrWhiteSpace(value) ? null : Normalize(value, maximumLength);

    private static void RestrictPermissions(string path, bool isDirectory)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, isDirectory
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                : UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (PlatformNotSupportedException)
        {
            // The runtime may not expose Unix permissions on an unusual filesystem.
        }
    }
}
