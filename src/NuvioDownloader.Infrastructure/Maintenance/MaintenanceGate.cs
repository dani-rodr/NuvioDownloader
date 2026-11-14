using NuvioDownloader.Core.Abstractions;

namespace NuvioDownloader.Infrastructure.Maintenance;

public sealed class MaintenanceGate : IMaintenanceGate
{
    private readonly object _sync = new();
    private int _activeOperations;
    private bool _draining;
    private TaskCompletionSource _idle = CompletedSource();

    public bool IsDraining
    {
        get { lock (_sync) return _draining; }
    }

    public int ActiveOperations
    {
        get { lock (_sync) return _activeOperations; }
    }

    public IDisposable EnterOperation(string operationName)
    {
        lock (_sync)
        {
            if (_draining)
            {
                throw new MaintenanceInProgressException();
            }

            if (_activeOperations++ == 0)
            {
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return new OperationLease(this);
        }
    }

    public void BeginDrain()
    {
        lock (_sync)
        {
            _draining = true;
        }
    }

    public Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            return _activeOperations == 0 ? Task.CompletedTask : _idle.Task.WaitAsync(cancellationToken);
        }
    }

    public void EndDrain()
    {
        lock (_sync)
        {
            _draining = false;
        }
    }

    private void ExitOperation()
    {
        lock (_sync)
        {
            if (--_activeOperations == 0)
            {
                _idle.TrySetResult();
            }
        }
    }

    private static TaskCompletionSource CompletedSource()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }

    private sealed class OperationLease(MaintenanceGate owner) : IDisposable
    {
        private MaintenanceGate? _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ExitOperation();
    }
}
