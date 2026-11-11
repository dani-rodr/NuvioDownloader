using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Infrastructure.Downloads;

public sealed class FfprobeVideoFileValidator(IOptions<MediaOptions> options) : IVideoFileValidator
{
    public async Task ValidateAsync(string filePath, CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = options.Value.FfprobePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-show_entries");
        startInfo.ArgumentList.Add("stream=codec_type");
        startInfo.ArgumentList.Add("-of");
        startInfo.ArgumentList.Add("json");
        startInfo.ArgumentList.Add(filePath);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Could not start the media validator. Install ffprobe or configure FFPROBE_PATH.");
            }
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new InvalidOperationException("Could not start the media validator. Install ffprobe or configure FFPROBE_PATH.", exception);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var output = await outputTask;
            _ = await errorTask;
            if (process.ExitCode != 0)
            {
                throw new InvalidDataException("The downloaded file is not a valid media container.");
            }

            using var document = JsonDocument.Parse(output);
            var hasVideoStream = document.RootElement.TryGetProperty("streams", out var streams)
                                 && streams.EnumerateArray().Any(stream =>
                                     stream.TryGetProperty("codec_type", out var type)
                                     && type.GetString() == "video");
            if (!hasVideoStream)
            {
                throw new InvalidDataException("The downloaded file contains no video stream.");
            }
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // The process exited between cancellation and termination.
            }

            throw;
        }
    }
}
