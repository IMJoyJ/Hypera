namespace Hypera.Platform.Services;

/// <summary>
/// Thread-safe, reference-counted tracker indicating whether at least one interactive play stage
/// is currently active in the host process (for example, allowing Android MAUI <c>MainActivity</c>
/// to intercept <c>Keycode.ButtonB</c> / system back navigation instead of exiting the application).
/// </summary>
public interface IPlaySessionActiveTracker
{
    /// <summary>
    /// Gets whether at least one play session scope is currently active.
    /// </summary>
    bool IsPlaySessionActive { get; }

    /// <summary>
    /// Gets the current number of active nested play session scopes.
    /// </summary>
    int ActiveSessionCount { get; }

    /// <summary>
    /// Marks a play session scope as active until the returned handle is disposed.
    /// Disposing the same handle multiple times is safe and decrements the count at most once.
    /// </summary>
    IDisposable BeginPlaySession();
}

/// <summary>
/// Lock-free, thread-safe <see cref="IPlaySessionActiveTracker"/> implementation.
/// </summary>
public sealed class PlaySessionActiveTracker : IPlaySessionActiveTracker
{
    private int _activeCount;

    public bool IsPlaySessionActive => Volatile.Read(ref _activeCount) > 0;

    public int ActiveSessionCount => Volatile.Read(ref _activeCount);

    public IDisposable BeginPlaySession()
    {
        Interlocked.Increment(ref _activeCount);
        return new ActiveScope(this);
    }

    private void ReleaseScope() => Interlocked.Decrement(ref _activeCount);

    private sealed class ActiveScope(PlaySessionActiveTracker owner) : IDisposable
    {
        private PlaySessionActiveTracker? _owner = owner;

        public void Dispose()
        {
            PlaySessionActiveTracker? target = Interlocked.Exchange(ref _owner, null);
            target?.ReleaseScope();
        }
    }
}
