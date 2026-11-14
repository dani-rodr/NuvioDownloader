using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Infrastructure.Maintenance;

namespace NuvioDownloader.Tests;

public sealed class MaintenanceGateTests
{
    [Fact]
    public async Task BeginDrain_RejectsNewWorkAndWaitsForExistingLease()
    {
        var gate = new MaintenanceGate();
        var lease = gate.EnterOperation("test");
        gate.BeginDrain();

        Assert.True(gate.IsDraining);
        Assert.Equal(1, gate.ActiveOperations);
        Assert.Throws<MaintenanceInProgressException>(() => gate.EnterOperation("new work"));

        var idle = gate.WaitForIdleAsync();
        Assert.False(idle.IsCompleted);
        lease.Dispose();
        await idle;

        Assert.Equal(0, gate.ActiveOperations);
        gate.EndDrain();
        using var next = gate.EnterOperation("resumed");
    }

    [Fact]
    public async Task WaitForIdleAsync_CanBeCancelledWithoutReopeningGate()
    {
        var gate = new MaintenanceGate();
        using var lease = gate.EnterOperation("test");
        gate.BeginDrain();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gate.WaitForIdleAsync(cancellation.Token));
        Assert.True(gate.IsDraining);
        Assert.Equal(1, gate.ActiveOperations);
    }

    [Fact]
    public void EndDrain_DoesNotDisposeDrainTokenWhileOperationLeaseIsActive()
    {
        var gate = new MaintenanceGate();
        using var lease = gate.EnterOperation("download");
        var token = gate.DrainToken;

        gate.BeginDrain();
        gate.EndDrain();

        var callbackInvoked = false;
        using var registration = token.Register(() => callbackInvoked = true);

        Assert.True(callbackInvoked);
        Assert.Equal(1, gate.ActiveOperations);
    }
}
