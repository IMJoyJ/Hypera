namespace Hypera.Web.UI.Services;

public sealed class HyperaLiveAnnouncerService : IHyperaLiveAnnouncer, IDisposable
{
    internal static readonly TimeSpan DefaultRepeatDelay = TimeSpan.FromMilliseconds(50);

    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _repeatDelay;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _lastAnnouncedAtByKey = new(StringComparer.Ordinal);

    private string _politeMessage = string.Empty;
    private string _assertiveMessage = string.Empty;
    private ITimer? _politeRepeatTimer;
    private ITimer? _assertiveRepeatTimer;
    private long _politeVersion;
    private long _assertiveVersion;
    private bool _disposed;

    public HyperaLiveAnnouncerService()
        : this(TimeProvider.System, DefaultRepeatDelay)
    {
    }

    internal HyperaLiveAnnouncerService(TimeProvider timeProvider, TimeSpan? repeatDelay = null)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _repeatDelay = repeatDelay is { } d && d >= TimeSpan.Zero ? d : DefaultRepeatDelay;
    }

    public string PoliteMessage
    {
        get
        {
            lock (_gate)
            {
                return _politeMessage;
            }
        }
    }

    public string AssertiveMessage
    {
        get
        {
            lock (_gate)
            {
                return _assertiveMessage;
            }
        }
    }

    public event Action? Changed;

    public void AnnouncePolite(
        string? message,
        bool forceRepeat = false,
        TimeSpan? throttle = null,
        string? throttleKey = null) =>
        Announce(message, LiveAnnouncementPoliteness.Polite, forceRepeat, throttle, throttleKey);

    public void AnnounceAssertive(
        string? message,
        bool forceRepeat = false,
        TimeSpan? throttle = null,
        string? throttleKey = null) =>
        Announce(message, LiveAnnouncementPoliteness.Assertive, forceRepeat, throttle, throttleKey);

    public void Announce(
        string? message,
        LiveAnnouncementPoliteness politeness = LiveAnnouncementPoliteness.Polite,
        bool forceRepeat = false,
        TimeSpan? throttle = null,
        string? throttleKey = null)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        string normalized = message.Trim();
        bool notify = false;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (throttle is { } window && window > TimeSpan.Zero)
            {
                string key = $"{(int)politeness}:{throttleKey ?? normalized}";
                DateTimeOffset now = _timeProvider.GetUtcNow();
                if (_lastAnnouncedAtByKey.TryGetValue(key, out DateTimeOffset previous) && (now - previous) < window)
                {
                    return;
                }

                _lastAnnouncedAtByKey[key] = now;
            }

            ref string current = ref GetMessageRef(politeness);
            ref ITimer? repeatTimer = ref GetTimerRef(politeness);
            ref long version = ref GetVersionRef(politeness);

            bool isSame = string.Equals(current, normalized, StringComparison.Ordinal);
            if (isSame && !forceRepeat)
            {
                return;
            }

            DisposeTimer(ref repeatTimer);
            version++;

            if (isSame && forceRepeat)
            {
                current = string.Empty;
                long expectedVersion = version;
                repeatTimer = _timeProvider.CreateTimer(
                    static state =>
                    {
                        var (self, targetPoliteness, text, ver) = ((HyperaLiveAnnouncerService, LiveAnnouncementPoliteness, string, long))state!;
                        self.CompleteRepeatAnnouncement(targetPoliteness, text, ver);
                    },
                    (this, politeness, normalized, expectedVersion),
                    _repeatDelay,
                    Timeout.InfiniteTimeSpan);
                notify = true;
            }
            else
            {
                current = normalized;
                notify = true;
            }
        }

        if (notify)
        {
            RaiseChanged();
        }
    }

    public void Clear(LiveAnnouncementPoliteness? politeness = null)
    {
        bool notify = false;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (politeness is null or LiveAnnouncementPoliteness.Polite)
            {
                DisposeTimer(ref _politeRepeatTimer);
                _politeVersion++;
                if (_politeMessage.Length > 0)
                {
                    _politeMessage = string.Empty;
                    notify = true;
                }
            }

            if (politeness is null or LiveAnnouncementPoliteness.Assertive)
            {
                DisposeTimer(ref _assertiveRepeatTimer);
                _assertiveVersion++;
                if (_assertiveMessage.Length > 0)
                {
                    _assertiveMessage = string.Empty;
                    notify = true;
                }
            }
        }

        if (notify)
        {
            RaiseChanged();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DisposeTimer(ref _politeRepeatTimer);
            DisposeTimer(ref _assertiveRepeatTimer);
            _lastAnnouncedAtByKey.Clear();
        }
    }

    private void CompleteRepeatAnnouncement(LiveAnnouncementPoliteness politeness, string text, long expectedVersion)
    {
        bool notify = false;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            ref long version = ref GetVersionRef(politeness);
            if (version != expectedVersion)
            {
                return;
            }

            ref ITimer? repeatTimer = ref GetTimerRef(politeness);
            DisposeTimer(ref repeatTimer);

            ref string current = ref GetMessageRef(politeness);
            current = text;
            notify = true;
        }

        if (notify)
        {
            RaiseChanged();
        }
    }

    private ref string GetMessageRef(LiveAnnouncementPoliteness politeness) =>
        ref (politeness == LiveAnnouncementPoliteness.Assertive ? ref _assertiveMessage : ref _politeMessage);

    private ref ITimer? GetTimerRef(LiveAnnouncementPoliteness politeness) =>
        ref (politeness == LiveAnnouncementPoliteness.Assertive ? ref _assertiveRepeatTimer : ref _politeRepeatTimer);

    private ref long GetVersionRef(LiveAnnouncementPoliteness politeness) =>
        ref (politeness == LiveAnnouncementPoliteness.Assertive ? ref _assertiveVersion : ref _politeVersion);

    private static void DisposeTimer(ref ITimer? timer)
    {
        if (timer is not null)
        {
            timer.Dispose();
            timer = null;
        }
    }

    private void RaiseChanged()
    {
        Changed?.Invoke();
    }
}
