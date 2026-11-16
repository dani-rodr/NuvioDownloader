namespace NuvioDownloader.Core.Abstractions;

public interface IMaintenanceGate
{
    bool IsDraining { get; }
    int ActiveOperations { get; }
    CancellationToken DrainToken { get; }
    IDisposable EnterOperation(string operationName);
    IDisposable EnterCancellationCleanup();
    void BeginDrain();
    Task WaitForIdleAsync(CancellationToken cancellationToken = default);
    Task WaitForAdmissionAsync(CancellationToken cancellationToken = default);
    void EndDrain();
}

public sealed class MaintenanceInProgressException() : InvalidOperationException(
    "Application maintenance is in progress. Try again when it is complete.");
