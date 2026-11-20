using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Logging;
using NuvioDownloader.Core.Settings;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Downloads;

namespace NuvioDownloader.Infrastructure.Maintenance;

public sealed class MaintenanceControlService(
    IMaintenanceGate gate,
    IOptions<MaintenanceControlOptions> controlOptions,
    IApplicationEventLog eventLog,
    ILogger<MaintenanceControlService> logger,
    DownloadCoordinator? downloads = null) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int MaximumRequestBytes = 4096;
    private string ControlDirectory => Path.GetDirectoryName(controlOptions.Value.RequestPath)!;
    private string RequestPath => controlOptions.Value.RequestPath;
    private string AcknowledgmentPath => controlOptions.Value.AcknowledgmentPath;
    private string? _activeRequestId;
    private string? _lastState;
    private int? _lastActiveCount;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Directory.CreateDirectory(ControlDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(AcknowledgmentPath)!);
        if (downloads is not null)
        {
            await downloads.WaitForRecoveryAsync(stoppingToken);
        }
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RefreshAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
                {
                    logger.LogWarning("Maintenance control state is unavailable; no host action was authorized.");
                    await ReleaseAsync("Unavailable", stoppingToken);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken);
            }
        }
        finally
        {
            gate.EndDrain();
        }
    }

    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var request = await ReadRequestAsync(cancellationToken);
        if (request is null)
        {
            await ReleaseAsync("Released", cancellationToken);
            return;
        }

        if (request.SchemaVersion != 1
            || !Guid.TryParseExact(request.RequestId, "N", out _)
            || request.Operation is not ("Update" or "CredentialChange" or "Restart")
            || request.CancelQueuedWork && request.Operation is not ("Update" or "Restart")
            || request.ExpiresAt <= DateTimeOffset.UtcNow
            || request.ExpiresAt > DateTimeOffset.UtcNow.AddHours(1))
        {
            await ReleaseAsync("Rejected", cancellationToken);
            return;
        }

        if (!string.Equals(_activeRequestId, request.RequestId, StringComparison.Ordinal))
        {
            if (_activeRequestId is not null)
            {
                gate.EndDrain();
            }

            _activeRequestId = request.RequestId;
            gate.BeginDrain();
            if (request.CancelQueuedWork && downloads is not null)
                await downloads.CancelForMaintenanceAsync(cancellationToken);
            _lastState = null;
            _lastActiveCount = null;
            await eventLog.WriteAsync("Information", "maintenance.drain_started", "Maintenance drain started.", correlationId: request.RequestId, cancellationToken: cancellationToken);
        }

        var state = gate.ActiveOperations == 0 ? "Idle" : "Draining";
        var activeOperations = gate.ActiveOperations;
        if (!string.Equals(_lastState, state, StringComparison.Ordinal) || _lastActiveCount != activeOperations)
        {
            await WriteAcknowledgmentAsync(new MaintenanceAcknowledgment(
                1,
                request.RequestId,
                state,
                activeOperations,
                DateTimeOffset.UtcNow), cancellationToken);
        }

        if (state == "Idle" && !string.Equals(_lastState, "Idle", StringComparison.Ordinal))
        {
            await eventLog.WriteAsync("Information", "maintenance.drain_idle", "All application operations are idle.", correlationId: request.RequestId, cancellationToken: cancellationToken);
        }
        _lastState = state;
        _lastActiveCount = activeOperations;
    }

    private async Task<MaintenanceRequestMessage?> ReadRequestAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(RequestPath))
        {
            return null;
        }

        if ((File.GetAttributes(RequestPath) & FileAttributes.ReparsePoint) != 0)
        {
            return null;
        }

        var info = new FileInfo(RequestPath);
        if (info.Length is <= 0 or > MaximumRequestBytes)
        {
            return null;
        }

        await using var stream = new FileStream(RequestPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
        return await JsonSerializer.DeserializeAsync<MaintenanceRequestMessage>(stream, JsonOptions, cancellationToken);
    }

    private async Task WriteAcknowledgmentAsync(MaintenanceAcknowledgment acknowledgment, CancellationToken cancellationToken)
    {
        var acknowledgmentDirectory = Path.GetDirectoryName(AcknowledgmentPath)!;
        Directory.CreateDirectory(acknowledgmentDirectory);
        var temporaryPath = Path.Combine(acknowledgmentDirectory, $".maintenance-ack-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                if (OperatingSystem.IsLinux())
                {
                    File.SetUnixFileMode(temporaryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                await JsonSerializer.SerializeAsync(stream, acknowledgment, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            File.Move(temporaryPath, AcknowledgmentPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private async Task ReleaseAsync(string state, CancellationToken cancellationToken)
    {
        if (_activeRequestId is null && _lastState == state)
        {
            return;
        }

        gate.EndDrain();
        var requestId = _activeRequestId ?? "none";
        _activeRequestId = null;
        _lastState = state;
        _lastActiveCount = null;
        await WriteAcknowledgmentAsync(new MaintenanceAcknowledgment(1, requestId, state, gate.ActiveOperations, DateTimeOffset.UtcNow), cancellationToken);
        if (requestId != "none")
        {
            await eventLog.WriteAsync("Warning", "maintenance.drain_released", "Maintenance drain was released without an update.", correlationId: requestId, cancellationToken: cancellationToken);
        }
    }
}
