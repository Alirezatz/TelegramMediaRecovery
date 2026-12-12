using System.Windows.Threading;
using TelegramMediaRecovery.Core.Browsing;

namespace TelegramMediaRecovery.Desktop.ViewModels;

/// <summary>Owns a scan and delivers source changes from concurrent readers to the UI in batches.</summary>
internal sealed class ActiveCatalog : IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private readonly Action<ActiveCatalog, IReadOnlyList<RecoveryObservation>> _apply;
    private readonly Dictionary<RecoveryItem, RecoveryObservation> _pending = [];
    private bool _scheduled;
    private bool _disposed;

    public ActiveCatalog(RecoverySession session, string inputPath, Dispatcher dispatcher,
        Action<ActiveCatalog, IReadOnlyList<RecoveryObservation>> apply)
    {
        (Session, InputPath, _dispatcher, _apply) = (session, inputPath, dispatcher, apply);
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += (_, _) => Flush();
        Session.Observed += Observe;
    }

    public RecoverySession Session { get; }
    public string InputPath { get; }
    public CancellationToken Token => _lifetime.Token;

    private void Observe(RecoveryObservation change)
    {
        lock (_pending)
        {
            if (_disposed) { return; }
            if (!_pending.TryGetValue(change.Item, out var previous) || change.Revision > previous.Revision)
            {
                _pending[change.Item] = change;
            }
            if (_scheduled) { return; }
            _scheduled = true;
        }
        _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            lock (_pending) { if (_scheduled && !_disposed) { _timer.Start(); } }
        });
    }

    public void Flush()
    {
        _timer.Stop();
        RecoveryObservation[] changes;
        lock (_pending)
        {
            _scheduled = false;
            if (_pending.Count == 0) { return; }
            changes = [.. _pending.Values];
            _pending.Clear();
        }
        _apply(this, changes);
    }

    public void Dispose()
    {
        Session.Observed -= Observe;
        _timer.Stop();
        lock (_pending)
        {
            _disposed = true;
            _pending.Clear();
        }
        _lifetime.Cancel();
        _lifetime.Dispose();
        Session.Dispose();
    }
}
