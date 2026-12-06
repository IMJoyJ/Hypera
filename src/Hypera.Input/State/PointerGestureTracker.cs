namespace Hypera.Input.State;

/// <summary>
/// Time-driven (<c>deltaMs</c>) stateful tracker for absolute pointer and touchscreen gestures:
/// single tap, vertical drag-to-scroll, long press, and two-finger tap.
/// </summary>
public sealed class PointerGestureTracker
{
    public const float DefaultDragThresholdPx = 14f;
    public const double DefaultLongPressMs = 433.0; // Matches 26 frames at 60 Hz

    public PointerGestureTracker(
        float dragThresholdPx = DefaultDragThresholdPx,
        double longPressMs = DefaultLongPressMs)
    {
        DragThresholdPx = float.IsFinite(dragThresholdPx) && dragThresholdPx > 0f
            ? dragThresholdPx
            : DefaultDragThresholdPx;
        LongPressMs = double.IsFinite(longPressMs) && longPressMs > 0.0
            ? longPressMs
            : DefaultLongPressMs;
    }

    public float DragThresholdPx { get; }

    public double LongPressMs { get; }

    public bool WasPressed { get; private set; }

    public bool IsDraggingScroll { get; private set; }

    public bool LongPressTriggered { get; private set; }

    public bool TwoFingerDetected { get; private set; }

    public float DownX { get; private set; }

    public float DownY { get; private set; }

    public float LastX { get; private set; }

    public float LastY { get; private set; }

    public float LastSeenRawX { get; private set; } = float.NaN;

    public float LastSeenRawY { get; private set; } = float.NaN;

    public float ScrollPixelAccumulator { get; set; }

    public double HeldMs { get; private set; }

    public bool HasRawMoved(short rawX, short rawY)
    {
        bool moved = float.IsNaN(LastSeenRawX)
            ? (rawX != 0 || rawY != 0)
            : (MathF.Abs(rawX - LastSeenRawX) >= 2f || MathF.Abs(rawY - LastSeenRawY) >= 2f);
        if (rawX != 0 || rawY != 0)
        {
            LastSeenRawX = rawX;
            LastSeenRawY = rawY;
        }

        return moved;
    }

    public void BeginPress(float logicalX, float logicalY, int pointerCount = 1)
    {
        WasPressed = true;
        IsDraggingScroll = false;
        LongPressTriggered = false;
        TwoFingerDetected = pointerCount >= 2;
        DownX = logicalX;
        DownY = logicalY;
        LastX = logicalX;
        LastY = logicalY;
        ScrollPixelAccumulator = 0f;
        HeldMs = 0.0;
    }

    public (bool BecameLongPress, float DragDeltaY) ContinuePress(
        float logicalX,
        float logicalY,
        int pointerCount,
        double deltaMs)
    {
        if (!WasPressed)
        {
            BeginPress(logicalX, logicalY, pointerCount);
            return (false, 0f);
        }

        if (double.IsFinite(deltaMs) && deltaMs > 0.0)
        {
            HeldMs += deltaMs;
        }

        if (pointerCount >= 2)
        {
            TwoFingerDetected = true;
        }

        float dxFromDown = logicalX - DownX;
        float dyFromDown = logicalY - DownY;
        float deltaY = logicalY - LastY;
        LastX = logicalX;
        LastY = logicalY;

        if (!IsDraggingScroll && !LongPressTriggered &&
            MathF.Abs(dyFromDown) >= DragThresholdPx &&
            MathF.Abs(dyFromDown) > MathF.Abs(dxFromDown) * 1.15f)
        {
            IsDraggingScroll = true;
        }

        bool becameLongPress = false;
        if (!IsDraggingScroll && !LongPressTriggered && !TwoFingerDetected && HeldMs >= LongPressMs)
        {
            float distSq = (dxFromDown * dxFromDown) + (dyFromDown * dyFromDown);
            if (distSq <= DragThresholdPx * DragThresholdPx)
            {
                LongPressTriggered = true;
                becameLongPress = true;
            }
        }

        return (becameLongPress, IsDraggingScroll ? deltaY : 0f);
    }

    public (bool WasSimpleTap, bool WasTwoFingerTap, bool WasLongPress) EndPress()
    {
        bool simpleTap = WasPressed && !IsDraggingScroll && !LongPressTriggered && !TwoFingerDetected;
        bool twoFinger = WasPressed && TwoFingerDetected && !IsDraggingScroll;
        bool longPress = WasPressed && LongPressTriggered;
        WasPressed = false;
        IsDraggingScroll = false;
        LongPressTriggered = false;
        TwoFingerDetected = false;
        ScrollPixelAccumulator = 0f;
        HeldMs = 0.0;
        return (simpleTap, twoFinger, longPress);
    }

    public void Reset()
    {
        WasPressed = false;
        IsDraggingScroll = false;
        LongPressTriggered = false;
        TwoFingerDetected = false;
        ScrollPixelAccumulator = 0f;
        HeldMs = 0.0;
        LastSeenRawX = float.NaN;
        LastSeenRawY = float.NaN;
    }
}
