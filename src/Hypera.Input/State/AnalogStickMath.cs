namespace Hypera.Input.State;

/// <summary>
/// Pure math utilities for analog thumbstick radial deadzone filtering, quadratic response curves,
/// and signed 16-bit / unsigned 8-bit hardware axis normalization.
/// </summary>
public static class AnalogStickMath
{
    public const float DefaultDeadzone = 0.22f;
    private const float MaxRawInt16 = 32767f;

    /// <summary>
    /// Applies a circular radial deadzone to a normalized 2D stick vector and rescales
    /// <c>[deadzone, 1]</c> smoothly onto <c>[0, 1]</c>, optionally applying quadratic curve scaling
    /// for fine precision at low deflection and full speed at the rim.
    /// </summary>
    public static (float X, float Y) ApplyRadialDeadzone(
        float x,
        float y,
        float deadzone = DefaultDeadzone,
        bool quadraticCurve = true)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y))
        {
            return (0f, 0f);
        }

        float dz = ClampDeadzone(deadzone);
        float mag = MathF.Sqrt((x * x) + (y * y));
        if (mag <= dz || mag <= float.Epsilon)
        {
            return (0f, 0f);
        }

        float clampedMag = MathF.Min(mag, 1f);
        float linear = (clampedMag - dz) / (1f - dz);
        float curved = quadraticCurve ? linear * linear : linear;
        float factor = curved / mag;
        return (x * factor, y * factor);
    }

    /// <summary>
    /// Normalizes a raw signed 16-bit thumbstick pair (<c>-32768..32767</c>) and applies
    /// circular radial deadzone filtering.
    /// </summary>
    public static (float X, float Y) NormalizeInt16Pair(
        short rawX,
        short rawY,
        float deadzone = DefaultDeadzone,
        bool quadraticCurve = true,
        bool invertY = false)
    {
        float nx = Math.Clamp(rawX / MaxRawInt16, -1f, 1f);
        float ny = Math.Clamp(rawY / MaxRawInt16, -1f, 1f);
        if (invertY)
        {
            ny = -ny;
        }

        return ApplyRadialDeadzone(nx, ny, deadzone, quadraticCurve);
    }

    /// <summary>
    /// Applies a 1D symmetric deadzone to a normalized axis in <c>[-1, 1]</c>.
    /// </summary>
    public static float ApplyAxisDeadzone(
        float value,
        float deadzone = DefaultDeadzone,
        bool quadraticCurve = false)
    {
        if (!float.IsFinite(value))
        {
            return 0f;
        }

        float dz = ClampDeadzone(deadzone);
        float clamped = Math.Clamp(value, -1f, 1f);
        float abs = MathF.Abs(clamped);
        if (abs <= dz)
        {
            return 0f;
        }

        float linear = (abs - dz) / (1f - dz);
        float curved = quadraticCurve ? linear * linear : linear;
        return MathF.CopySign(Math.Clamp(curved, 0f, 1f), clamped);
    }

    /// <summary>
    /// Normalizes a raw signed 16-bit single axis (<c>-32768..32767</c>) and applies deadzone filtering.
    /// </summary>
    public static float NormalizeInt16Axis(
        short raw,
        float deadzone = DefaultDeadzone,
        bool quadraticCurve = false,
        bool invert = false)
    {
        float norm = Math.Clamp(raw / MaxRawInt16, -1f, 1f);
        if (invert)
        {
            norm = -norm;
        }

        return ApplyAxisDeadzone(norm, deadzone, quadraticCurve);
    }

    /// <summary>
    /// Normalizes an unsigned 8-bit trigger reading (<c>0..255</c>) into <c>[0, 1]</c>.
    /// </summary>
    public static float NormalizeByteTrigger(byte raw, byte threshold = 0)
    {
        if (raw <= threshold)
        {
            return 0f;
        }

        if (threshold >= 255)
        {
            return 0f;
        }

        return Math.Clamp((raw - threshold) / (float)(255 - threshold), 0f, 1f);
    }

    private static float ClampDeadzone(float deadzone) =>
        float.IsFinite(deadzone) ? Math.Clamp(deadzone, 0f, 0.95f) : DefaultDeadzone;
}
