using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Logging;
using NuvioDownloader.Core.Settings;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Maintenance;

namespace NuvioDownloader.Tests;

public sealed class MaintenanceControlServiceTests
{
    [Theory]
    [InlineData("Update")]
    [InlineData("Restart")]
    public async Task ValidRequestClosesAdmissionUntilHelperRemovesIt(string operation)
    {
        var root = Path.Combine(Path.GetTempPath(), $"nuvio-maintenance-control-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "maintenance"));
        Directory.CreateDirectory(Path.Combine(root, "ack"));
        using var loggerFactory = LoggerFactory.Create(_ => { });
        var gate = new MaintenanceGate();
        var service = new MaintenanceControlService(
            gate,
            Options.Create(new NuvioDownloader.Infrastructure.Configuration.MaintenanceControlOptions
            {
                RequestPath = Path.Combine(root, "maintenance", "maintenance-request.json"),
                AcknowledgmentPath = Path.Combine(root, "ack", "maintenance-ack.json")
            }),
            new FakeEventLog(),
            loggerFactory.CreateLogger<MaintenanceControlService>());
        var requestId = Guid.NewGuid().ToString("N");
        var requestPath = Path.Combine(root, "maintenance", "maintenance-request.json");
        var acknowledgmentPath = Path.Combine(root, "ack", "maintenance-ack.json");

        try
        {
            await File.WriteAllTextAsync(requestPath, JsonSerializer.Serialize(
                new MaintenanceRequestMessage(1, requestId, operation, DateTimeOffset.UtcNow.AddMinutes(1), operation == "Restart"),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            await service.StartAsync(CancellationToken.None);

            var acknowledgment = await WaitForAcknowledgmentAsync(acknowledgmentPath, requestId);
            Assert.Equal("Idle", acknowledgment.State);
            Assert.True(gate.IsDraining);
            Assert.Throws<NuvioDownloader.Core.Abstractions.MaintenanceInProgressException>(() => gate.EnterOperation("test"));

            File.Delete(requestPath);
            await WaitUntilAsync(() => !gate.IsDraining);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<MaintenanceAcknowledgment> WaitForAcknowledgmentAsync(string path, string requestId)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (File.Exists(path))
            {
                var acknowledgment = JsonSerializer.Deserialize<MaintenanceAcknowledgment>(
                    await File.ReadAllTextAsync(path), new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (acknowledgment?.RequestId == requestId && acknowledgment.State == "Idle")
                {
                    return acknowledgment;
                }
            }
            await Task.Delay(20);
        }

        throw new TimeoutException("Maintenance acknowledgment did not arrive.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (condition())
            {
                return;
            }
            await Task.Delay(20);
        }

        throw new TimeoutException("Maintenance gate did not reopen.");
    }

    private sealed class FakeEventLog : IApplicationEventLog
    {
        public Task WriteAsync(string severity, string code, string message, string? contentId = null, string? movieTitle = null, string? correlationId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<NuvioDownloader.Core.Logging.ApplicationEvent>> ReadRecentAsync(int count = 200, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NuvioDownloader.Core.Logging.ApplicationEvent>>([]);
    }
}
