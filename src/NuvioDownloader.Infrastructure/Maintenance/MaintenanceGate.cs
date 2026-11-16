using NuvioDownloader.Core.Abstractions;

namespace NuvioDownloader.Infrastructure.Maintenance;

public sealed class MaintenanceGate : IMaintenanceGate
{
    private readonly object _sync = new();
    private int _activeOperations;
    private int _drainCancellationCalls;
    private bool _draining;
    private TaskCompletionSource _idle = CompletedSource();
    private TaskCompletionSource _admission = CompletedSource();
    private CancellationTokenSource _drainCancellation = new();
    private readonly List<CancellationTokenSource> _retiredDrainCancellations = [];

    public MaintenanceGate(bool startClosed = false)
    {
        if (startClosed)
        {
            _draining = true;
            _admission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _drainCancellation.Cancel();
        }
    }

    public bool IsDraining
    {
        get { lock (_sync) return _draining; }
    }

    public int ActiveOperations
    {
        get { lock (_sync) return _activeOperations; }
    }

    public CancellationToken DrainToken
    {
        get { lock (_sync) return _drainCancellation.Token; }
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

    public IDisposable EnterCancellationCleanup()
    {
        lock (_sync)
        {
            if (!_draining) throw new InvalidOperationException("Cancellation cleanup is only valid during maintenance.");
            if (_activeOperations++ == 0)
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return new OperationLease(this);
        }
    }

    public void BeginDrain()
    {
        CancellationTokenSource? cancellation = null;
        lock (_sync)
        {
            if (!_draining)
            {
                _draining = true;
                _admission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                cancellation = _drainCancellation;
                _drainCancellationCalls++;
            }
        }

        if (cancellation is not null)
        {
            try
            {
                cancellation.Cancel();
            }
            finally
            {
                List<CancellationTokenSource>? retired;
                lock (_sync)
                {
                    _drainCancellationCalls--;
                    retired = TakeRetiredIfUnused();
                }
                DisposeRetired(retired);
            }
        }
    }

    public Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            return _activeOperations == 0 ? Task.CompletedTask : _idle.Task.WaitAsync(cancellationToken);
        }
    }

    public Task WaitForAdmissionAsync(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            return _draining ? _admission.Task.WaitAsync(cancellationToken) : Task.CompletedTask;
        }
    }

    public void EndDrain()
    {
        List<CancellationTokenSource>? retired = null;
        lock (_sync)
        {
            if (_draining)
            {
                _draining = false;
                _admission.TrySetResult();
                _retiredDrainCancellations.Add(_drainCancellation);
                _drainCancellation = new CancellationTokenSource();
                retired = TakeRetiredIfUnused();
            }
        }

        DisposeRetired(retired);
    }

    private void ExitOperation()
    {
        List<CancellationTokenSource>? retired = null;
        lock (_sync)
        {
            if (--_activeOperations == 0)
            {
                _idle.TrySetResult();
                retired = TakeRetiredIfUnused();
            }
        }

        DisposeRetired(retired);
    }

    private List<CancellationTokenSource>? TakeRetiredIfUnused()
    {
        if (_activeOperations != 0 || _drainCancellationCalls != 0 || _retiredDrainCancellations.Count == 0)
        {
            return null;
        }

        var retired = new List<CancellationTokenSource>(_retiredDrainCancellations);
        _retiredDrainCancellations.Clear();
        return retired;
    }

    private static void DisposeRetired(List<CancellationTokenSource>? retired)
    {
        if (retired is null)
        {
            return;
        }

        foreach (var cancellation in retired)
        {
            cancellation.Dispose();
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
