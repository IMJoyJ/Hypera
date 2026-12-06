using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Hypera.Input.Models;

namespace Hypera.Input.State;

/// <summary>
/// Zero-dependency Windows XInput backend loading <c>xinput1_4.dll</c> → <c>xinput1_3.dll</c> → <c>xinput9_1_0.dll</c>
/// via <see cref="NativeLibrary"/>, with empty-slot backoff probing and strict active-window gating.
/// Safe to compile cross-platform (non-Windows builds guard all native calls behind <see cref="OperatingSystem.IsWindows"/>).
/// </summary>
public sealed unsafe class Win32XInputGamepadProvider : IGamepadProvider
{
    public const int MaxUserSlots = 4;
    public const byte DefaultTriggerThreshold = 30; // XINPUT_GAMEPAD_TRIGGER_THRESHOLD
    public const double DefaultEmptySlotProbeIntervalMs = 750.0;

    private const uint ErrorSuccess = 0;

    private static readonly string[] DllCandidates =
    [
        "xinput1_4.dll",
        "xinput1_3.dll",
        "xinput9_1_0.dll",
    ];

    private readonly byte _triggerThreshold;
    private readonly long _probeIntervalTicks;
    private readonly Func<long> _timestampProvider;

    private nint _libraryHandle;
    private delegate* unmanaged[Stdcall]<uint, XInputState*, uint> _getState;
    private string? _loadedDllName;
    private int _connectedSlot = -1;
    private long _lastProbeTimestamp;
    private volatile bool _windowActive = true;
    private bool _disposed;

    [SupportedOSPlatform("windows")]
    public Win32XInputGamepadProvider(
        byte triggerThreshold = DefaultTriggerThreshold,
        double emptySlotProbeIntervalMs = DefaultEmptySlotProbeIntervalMs)
        : this(triggerThreshold, emptySlotProbeIntervalMs, Stopwatch.GetTimestamp, loadNative: true)
    {
    }

    private Win32XInputGamepadProvider(
        byte triggerThreshold,
        double emptySlotProbeIntervalMs,
        Func<long> timestampProvider,
        bool loadNative)
    {
        _triggerThreshold = triggerThreshold;
        double clampedMs = double.IsFinite(emptySlotProbeIntervalMs)
            ? Math.Clamp(emptySlotProbeIntervalMs, 100.0, 5000.0)
            : DefaultEmptySlotProbeIntervalMs;
        _probeIntervalTicks = (long)(clampedMs * (Stopwatch.Frequency / 1000.0));
        _timestampProvider = timestampProvider;
        _lastProbeTimestamp = timestampProvider() - _probeIntervalTicks;

        if (loadNative && OperatingSystem.IsWindows())
        {
            TryLoadXInput();
        }
    }

    /// <summary>
    /// Cross-platform safe factory returning a provider instance on Windows when an XInput DLL is available,
    /// or <see langword="null"/> on non-Windows platforms or if no XInput library can be loaded.
    /// </summary>
    public static Win32XInputGamepadProvider? TryCreate(
        byte triggerThreshold = DefaultTriggerThreshold,
        double emptySlotProbeIntervalMs = DefaultEmptySlotProbeIntervalMs)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var provider = new Win32XInputGamepadProvider(triggerThreshold, emptySlotProbeIntervalMs);
        if (!provider.IsBackendLoaded)
        {
            provider.Dispose();
            return null;
        }

        return provider;
    }

    public bool IsBackendLoaded => _getState is not null && !_disposed;

    public bool IsConnected => !_disposed && _connectedSlot >= 0;

    public string? DeviceName => !_disposed && _connectedSlot >= 0
        ? $"XInput Controller #{_connectedSlot + 1} ({_loadedDllName})"
        : null;

    public int ConnectedSlot => _disposed ? -1 : _connectedSlot;

    public void SetWindowActive(bool active)
    {
        _windowActive = active;
    }

    public bool TryPoll(out GamepadStateSnapshot snapshot)
    {
        snapshot = GamepadStateSnapshot.Neutral;
        if (_disposed || _getState is null || !OperatingSystem.IsWindows())
        {
            return false;
        }

        // Strict active-window gate: emit neutral state whenever the host window is unfocused.
        if (!_windowActive)
        {
            return false;
        }

        XInputState raw = default;

        if (_connectedSlot >= 0)
        {
            uint result = _getState((uint)_connectedSlot, &raw);
            if (result == ErrorSuccess)
            {
                snapshot = TranslateXInputGamepad(in raw.Gamepad, _triggerThreshold);
                return true;
            }

            // Disconnected; fall back to backoff probing across all 4 slots.
            _connectedSlot = -1;
            _lastProbeTimestamp = _timestampProvider();
            return false;
        }

        long now = _timestampProvider();
        if ((now - _lastProbeTimestamp) < _probeIntervalTicks)
        {
            return false;
        }

        _lastProbeTimestamp = now;
        for (uint slot = 0; slot < MaxUserSlots; slot++)
        {
            if (_getState(slot, &raw) == ErrorSuccess)
            {
                _connectedSlot = (int)slot;
                snapshot = TranslateXInputGamepad(in raw.Gamepad, _triggerThreshold);
                return true;
            }
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _getState = null;
        _connectedSlot = -1;

        if (_libraryHandle != 0)
        {
            NativeLibrary.Free(_libraryHandle);
            _libraryHandle = 0;
        }
    }

    private void TryLoadXInput()
    {
        for (int i = 0; i < DllCandidates.Length; i++)
        {
            string dll = DllCandidates[i];
            if (!NativeLibrary.TryLoad(dll, out nint handle))
            {
                continue;
            }

            if (NativeLibrary.TryGetExport(handle, "XInputGetState", out nint proc) && proc != 0)
            {
                _libraryHandle = handle;
                _getState = (delegate* unmanaged[Stdcall]<uint, XInputState*, uint>)proc;
                _loadedDllName = dll;
                return;
            }

            NativeLibrary.Free(handle);
        }
    }

    internal static GamepadStateSnapshot TranslateXInputGamepad(in XInputGamepad pad, byte triggerThreshold = DefaultTriggerThreshold)
    {
        uint mask = 0u;
        ushort b = pad.Buttons;

        if ((b & 0x0001) != 0) mask |= GamepadStateSnapshot.ButtonBit(GamepadButton.DpadUp);
        if ((b & 0x0002) != 0) mask |= GamepadStateSnapshot.ButtonBit(GamepadButton.DpadDown);
        if ((b & 0x0004) != 0) mask |= GamepadStateSnapshot.ButtonBit(GamepadButton.DpadLeft);
        if ((b & 0x0008) != 0) mask |= GamepadStateSnapshot.ButtonBit(GamepadButton.DpadRight);
        if ((b & 0x0010) != 0) mask |= GamepadStateSnapshot.ButtonBit(GamepadButton.Start);
        if ((b & 0x0020) != 0) mask |= GamepadStateSnapshot.ButtonBit(GamepadButton.Select);
        if ((b & 0x0040) != 0) mask |= GamepadStateSnapshot.ButtonBit(GamepadButton.L3);
        if ((b & 0x0080) != 0) mask |= GamepadStateSnapshot.ButtonBit(GamepadButton.R3);
        if ((b & 0x0100) != 0) mask |= GamepadStateSnapshot.ButtonBit(GamepadButton.L1);
        if ((b & 0x0200) != 0) mask |= GamepadStateSnapshot.ButtonBit(GamepadButton.R1);
        if ((b & 0x1000) != 0) mask |= GamepadStateSnapshot.ButtonBit(GamepadButton.South);
        if ((b & 0x2000) != 0) mask |= GamepadStateSnapshot.ButtonBit(GamepadButton.East);
        if ((b & 0x4000) != 0) mask |= GamepadStateSnapshot.ButtonBit(GamepadButton.West);
        if ((b & 0x8000) != 0) mask |= GamepadStateSnapshot.ButtonBit(GamepadButton.North);

        if (pad.LeftTrigger >= triggerThreshold) mask |= GamepadStateSnapshot.ButtonBit(GamepadButton.L2);
        if (pad.RightTrigger >= triggerThreshold) mask |= GamepadStateSnapshot.ButtonBit(GamepadButton.R2);

        // XInput reports +Y as UP; invert to match W3C Standard Gamepad / screen space (+Y DOWN).
        float leftX = Math.Clamp(pad.ThumbLX / 32767f, -1f, 1f);
        float leftY = Math.Clamp(-(pad.ThumbLY / 32767f), -1f, 1f);
        float rightX = Math.Clamp(pad.ThumbRX / 32767f, -1f, 1f);
        float rightY = Math.Clamp(-(pad.ThumbRY / 32767f), -1f, 1f);

        float lt = AnalogStickMath.NormalizeByteTrigger(pad.LeftTrigger, threshold: 0);
        float rt = AnalogStickMath.NormalizeByteTrigger(pad.RightTrigger, threshold: 0);

        return new GamepadStateSnapshot(
            IsConnected: true,
            ButtonsMask: mask,
            LeftX: leftX,
            LeftY: leftY,
            RightX: rightX,
            RightY: rightY,
            LeftTrigger: lt,
            RightTrigger: rt);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct XInputGamepad
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct XInputState
    {
        public uint PacketNumber;
        public XInputGamepad Gamepad;
    }
}
