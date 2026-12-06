using Hypera.Rendering;

namespace Hypera.Input.State;

/// <summary>
/// Time-driven (<c>deltaMs</c>) Delayed Auto-Shift (DAS) and Auto-Repeat Rate (ARR) repeater
/// for frame-rate-independent menu and scroll navigation.
/// </summary>
public sealed class DirectionalRepeater
{
    public const double DefaultInitialDelayMs = 300.0;
    public const double DefaultRepeatIntervalMs = 83.0;

    private readonly bool[] _wasDown;
    private readonly bool[] _inRepeat;
    private readonly double[] _elapsedMs;
    private NavigationDirection? _activeCardinal;

    public DirectionalRepeater(
        int channelCount = 4,
        double initialDelayMs = DefaultInitialDelayMs,
        double repeatIntervalMs = DefaultRepeatIntervalMs)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(channelCount, 1);
        if (!double.IsFinite(initialDelayMs) || initialDelayMs <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialDelayMs), "Initial delay must be positive and finite.");
        }

        if (!double.IsFinite(repeatIntervalMs) || repeatIntervalMs <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(repeatIntervalMs), "Repeat interval must be positive and finite.");
        }

        ChannelCount = channelCount;
        InitialDelayMs = initialDelayMs;
        RepeatIntervalMs = repeatIntervalMs;
        _wasDown = new bool[channelCount];
        _inRepeat = new bool[channelCount];
        _elapsedMs = new double[channelCount];
    }

    public int ChannelCount { get; }

    public double InitialDelayMs { get; }

    public double RepeatIntervalMs { get; }

    /// <summary>
    /// Advances a single independent channel by <paramref name="deltaMs"/> milliseconds.
    /// Returns <see langword="true"/> immediately on the rising press edge, after <see cref="InitialDelayMs"/>,
    /// and every <see cref="RepeatIntervalMs"/> thereafter while held.
    /// </summary>
    public bool Update(int index, bool isDown, double deltaMs)
    {
        if ((uint)index >= (uint)ChannelCount)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        if (!isDown)
        {
            _wasDown[index] = false;
            _inRepeat[index] = false;
            _elapsedMs[index] = 0.0;
            return false;
        }

        if (!_wasDown[index])
        {
            _wasDown[index] = true;
            _inRepeat[index] = false;
            _elapsedMs[index] = 0.0;
            return true;
        }

        double safeDelta = double.IsFinite(deltaMs) && deltaMs > 0.0 ? deltaMs : 0.0;
        _elapsedMs[index] += safeDelta;

        if (!_inRepeat[index])
        {
            if (_elapsedMs[index] >= InitialDelayMs)
            {
                _inRepeat[index] = true;
                double remainder = _elapsedMs[index] - InitialDelayMs;
                _elapsedMs[index] = remainder >= RepeatIntervalMs ? remainder % RepeatIntervalMs : remainder;
                return true;
            }

            return false;
        }

        if (_elapsedMs[index] >= RepeatIntervalMs)
        {
            _elapsedMs[index] %= RepeatIntervalMs;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Updates mutually exclusive 4-way cardinal input (channels 0=Up, 1=Down, 2=Left, 3=Right),
    /// cancelling opposing pairs and resetting repeat timers cleanly whenever the active direction changes.
    /// </summary>
    public NavigationDirection? UpdateCardinal(bool up, bool down, bool left, bool right, double deltaMs)
    {
        if (ChannelCount < 4)
        {
            throw new InvalidOperationException("UpdateCardinal requires at least 4 channels.");
        }

        if (up && down) { up = false; down = false; }
        if (left && right) { left = false; right = false; }

        NavigationDirection? desired = up ? NavigationDirection.Up
            : down ? NavigationDirection.Down
            : left ? NavigationDirection.Left
            : right ? NavigationDirection.Right
            : null;

        if (desired != _activeCardinal)
        {
            if (_activeCardinal.HasValue)
            {
                ResetChannel((int)_activeCardinal.Value);
            }

            _activeCardinal = desired;
        }

        if (!desired.HasValue)
        {
            return null;
        }

        return Update((int)desired.Value, isDown: true, deltaMs) ? desired.Value : null;
    }

    public void ResetChannel(int index)
    {
        if ((uint)index >= (uint)ChannelCount)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        _wasDown[index] = false;
        _inRepeat[index] = false;
        _elapsedMs[index] = 0.0;
        if (_activeCardinal.HasValue && (int)_activeCardinal.Value == index)
        {
            _activeCardinal = null;
        }
    }

    public void Reset()
    {
        Array.Clear(_wasDown);
        Array.Clear(_inRepeat);
        Array.Clear(_elapsedMs);
        _activeCardinal = null;
    }
}
