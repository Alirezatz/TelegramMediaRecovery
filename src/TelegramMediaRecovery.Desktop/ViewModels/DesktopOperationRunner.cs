using System.Windows.Threading;
using TelegramMediaRecovery.Core.Browsing;

namespace TelegramMediaRecovery.Desktop.ViewModels;

/// <summary>Owns the dispatcher operation, its sampled progress, and cancellation through shutdown.</summary>
internal sealed class DesktopOperationRunner(Dispatcher dispatcher) : IDisposable
{
    private Operation? _active;
    private int _drains;
    private bool _closing;

    public bool IsDisposed { get; private set; }
    public bool IsBusy => _active is not null;
    public bool CanStartWork => !_closing && !IsDisposed && _drains == 0;
    public bool CanCancel => _active?.Cancellation.IsCancellationRequested == false;
    public event Action? BusyChanged;
    public event Action? AvailabilityChanged;
    public event Action<RecoveryProgress>? ProgressChanged;

    public Task RunAsync(Action started, Func<CancellationToken, IProgress<RecoveryProgress>, Task> work)
    {
        if (!CanStartWork || IsBusy) { return Task.CompletedTask; }
        // Register completion before notifying bindings that may start draining the operation.
        var operation = new Operation();
        _active = operation;
        _ = ExecuteAsync(operation, started, work);
        return operation.Completion.Task;
    }

    private async Task ExecuteAsync(Operation operation, Action started, Func<CancellationToken, IProgress<RecoveryProgress>, Task> work)
    {
        DispatcherTimer? timer = null;
        try
        {
            try
            {
                timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background,
                    (_, _) => PublishProgress(operation), dispatcher);
                started();
                BusyChanged?.Invoke();
                await work(operation.Cancellation.Token, operation);
            }
            finally
            {
                timer?.Stop();
                _active = null;
                operation.Cancellation.Dispose();
                BusyChanged?.Invoke();
            }
            operation.Completion.SetResult();
        }
        catch (Exception error) { operation.Completion.SetException(error); }
    }

    private void PublishProgress(Operation operation)
    {
        if (ReferenceEquals(operation, _active) && !operation.Cancellation.IsCancellationRequested && operation.TakeProgress() is { } progress)
        {
            ProgressChanged?.Invoke(progress);
        }
    }

    public bool Cancel()
    {
        if (_active?.Cancellation is not { IsCancellationRequested: false } cancellation) { return false; }
        cancellation.Cancel();
        return true;
    }

    public async Task DrainAsync(Func<Task> stopCatalogWork, bool closing = false)
    {
        if (closing) { _closing = true; }
        _drains++;
        try
        {
            var operation = _active;
            operation?.Cancellation.Cancel();
            AvailabilityChanged?.Invoke();
            await Task.WhenAll(operation?.Completion.Task ?? Task.CompletedTask, stopCatalogWork());
        }
        finally
        {
            _drains--;
            AvailabilityChanged?.Invoke();
        }
    }

    public void Dispose()
    {
        if (IsDisposed) { return; }
        IsDisposed = true;
        Cancel();
    }

    private sealed class Operation : IProgress<RecoveryProgress>
    {
        private readonly Lock _gate = new();
        private RecoveryProgress? _pending;
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Report(RecoveryProgress value)
        {
            lock (_gate) { if (_pending is null || value.Completed >= _pending.Completed) { _pending = value; } }
        }

        public RecoveryProgress? TakeProgress()
        {
            lock (_gate)
            {
                var latest = _pending;
                _pending = null;
                return latest;
            }
        }
    }
}
