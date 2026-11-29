using Avalonia.Threading;

namespace Modular.Gui.Services;

/// <summary>
/// Runs a reload on the UI thread once a burst of change notifications has settled, so a batch
/// of installs reloads a list once, not once per mod. Requests may come from any thread.
/// </summary>
public sealed class DispatcherReload(Action reload, TimeSpan? delay = null)
{
    private readonly TimeSpan _delay = delay ?? TimeSpan.FromMilliseconds(400);
    private Timer? _timer;

    public void Request()
    {
        var timer = new Timer(_ => Dispatcher.UIThread.Post(reload), null, Timeout.Infinite, Timeout.Infinite);
        Interlocked.Exchange(ref _timer, timer)?.Dispose();
        timer.Change(_delay, Timeout.InfiniteTimeSpan);
    }
}
