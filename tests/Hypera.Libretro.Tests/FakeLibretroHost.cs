using Hypera.Libretro.Core;
using Hypera.Libretro.Native;

namespace Hypera.Libretro.Tests;

internal sealed class FakeLibretroHost : ILibretroHostCallbacks
{
    public bool CanDupe { get; set; } = true;
    public bool SupportsInputBitmasks { get; set; } = true;

    public string? SystemDirectory { get; set; }
    public string? SaveDirectory { get; set; }

    public Dictionary<string, string?> Variables { get; } = new(StringComparer.Ordinal);
    public bool VariablesUpdated { get; set; }

    public uint JoypadBits { get; set; }
    public short LeftStickX { get; set; }
    public short LeftStickY { get; set; }
    public short RightStickX { get; set; }
    public short RightStickY { get; set; }

    public bool MouseLeft { get; set; }
    public bool MouseRight { get; set; }
    public bool MouseMiddle { get; set; }
    public short MouseWheelUp { get; set; }
    public short MouseWheelDown { get; set; }

    public short PointerX { get; set; }
    public short PointerY { get; set; }
    public bool PointerPressed { get; set; }
    public int PointerCount { get; set; }
    public bool PointerOffscreen { get; set; }

    public int SavestateContext { get; set; } = LibretroAbi.SavestateContextNormal;
    public bool RejectPixelFormat { get; set; }

    public int VideoFramesSubmitted { get; private set; }
    public int DupedFramesSubmitted { get; private set; }
    public uint LastFrameWidth { get; private set; }
    public uint LastFrameHeight { get; private set; }
    public nuint LastFramePitch { get; private set; }
    public byte[]? LastFrameBgra { get; private set; }

    public ulong TotalAudioFramesSubmitted { get; private set; }
    public short LastAudioPeakAbs { get; private set; }

    public List<(string Message, int Level, uint DurationMs, uint Priority)> OsdMessages { get; } = [];
    public List<(int Level, string Message)> Logs { get; } = [];
    public List<(uint BaseWidth, uint BaseHeight, float AspectRatio)> GeometryUpdates { get; } = [];
    public List<(uint BaseWidth, uint BaseHeight, uint MaxWidth, uint MaxHeight, float AspectRatio, double Fps, double SampleRate)> SystemAvInfoUpdates { get; } = [];

    public int? PixelFormatSet { get; private set; }
    public ulong? SerializationQuirksSet { get; private set; }
    public IReadOnlyList<CoreOptionDefinition>? RegisteredOptions { get; private set; }
    public int InputDescriptorsRegisteredCount { get; private set; }
    public int ControllerInfoRegisteredCount { get; private set; }
    public int PollCount { get; private set; }

    public Func<string, string, string, string?>? NativeImeDialogHandler { get; set; }

    public void SetJoypadButton(uint joypadId, bool pressed)
    {
        uint mask = 1u << (int)joypadId;
        if (pressed)
        {
            JoypadBits |= mask;
        }
        else
        {
            JoypadBits &= ~mask;
        }
    }

    public void ClearInputs()
    {
        JoypadBits = 0;
        LeftStickX = 0;
        LeftStickY = 0;
        RightStickX = 0;
        RightStickY = 0;
        MouseLeft = false;
        MouseRight = false;
        MouseMiddle = false;
        MouseWheelUp = 0;
        MouseWheelDown = 0;
        PointerPressed = false;
        PointerCount = 0;
    }

    public void SetPointerLogical(float logicalX, float logicalY, int vpW, int vpH, bool pressed, int count = 1)
    {
        float tx = vpW > 1 ? Math.Clamp(logicalX / (vpW - 1), 0f, 1f) : 0.5f;
        float ty = vpH > 1 ? Math.Clamp(logicalY / (vpH - 1), 0f, 1f) : 0.5f;

        PointerX = (short)Math.Clamp(MathF.Round(((tx * 2f) - 1f) * 32767f), -32767, 32767);
        PointerY = (short)Math.Clamp(MathF.Round(((ty * 2f) - 1f) * 32767f), -32767, 32767);
        PointerPressed = pressed;
        PointerCount = pressed ? Math.Max(1, count) : 0;
        PointerOffscreen = false;
    }

    public string? GetSystemDirectory() => SystemDirectory;

    public string? GetSaveDirectory() => SaveDirectory;

    public string? GetVariable(string key) =>
        Variables.TryGetValue(key, out string? value) ? value : null;

    public bool CheckVariablesUpdated()
    {
        bool updated = VariablesUpdated;
        VariablesUpdated = false;
        return updated;
    }

    public bool SetPixelFormat(int pixelFormat)
    {
        PixelFormatSet = pixelFormat;
        return !RejectPixelFormat;
    }

    public void SetSerializationQuirks(ulong quirks) => SerializationQuirksSet = quirks;

    public int GetSavestateContext() => SavestateContext;

    public void SetGeometry(uint baseWidth, uint baseHeight, float aspectRatio) =>
        GeometryUpdates.Add((baseWidth, baseHeight, aspectRatio));

    public void SetSystemAvInfo(
        uint baseWidth,
        uint baseHeight,
        uint maxWidth,
        uint maxHeight,
        float aspectRatio,
        double fps,
        double sampleRate) =>
        SystemAvInfoUpdates.Add((baseWidth, baseHeight, maxWidth, maxHeight, aspectRatio, fps, sampleRate));

    public void RegisterCoreOptions(IReadOnlyList<CoreOptionDefinition> definitions) =>
        RegisteredOptions = definitions;

    public void RegisterInputDescriptors() => InputDescriptorsRegisteredCount++;

    public void RegisterControllerInfo() => ControllerInfoRegisteredCount++;

    public void PollInput() => PollCount++;

    public short GetInputState(uint port, uint device, uint index, uint id)
    {
        if (port != 0)
        {
            return 0;
        }

        return device switch
        {
            LibretroAbi.RetroDeviceJoypad => id == LibretroAbi.JoypadMask
                ? unchecked((short)(ushort)JoypadBits)
                : id <= LibretroAbi.JoypadR3 && (JoypadBits & (1u << (int)id)) != 0
                    ? (short)1
                    : (short)0,

            LibretroAbi.RetroDeviceAnalog => (index, id) switch
            {
                (LibretroAbi.AnalogIndexLeft, LibretroAbi.AnalogIdX) => LeftStickX,
                (LibretroAbi.AnalogIndexLeft, LibretroAbi.AnalogIdY) => LeftStickY,
                (LibretroAbi.AnalogIndexRight, LibretroAbi.AnalogIdX) => RightStickX,
                (LibretroAbi.AnalogIndexRight, LibretroAbi.AnalogIdY) => RightStickY,
                _ => 0,
            },

            LibretroAbi.RetroDeviceMouse => id switch
            {
                LibretroAbi.MouseLeft => MouseLeft ? (short)1 : (short)0,
                LibretroAbi.MouseRight => MouseRight ? (short)1 : (short)0,
                LibretroAbi.MouseMiddle => MouseMiddle ? (short)1 : (short)0,
                LibretroAbi.MouseWheelUp => MouseWheelUp,
                LibretroAbi.MouseWheelDown => MouseWheelDown,
                _ => 0,
            },

            LibretroAbi.RetroDevicePointer => id switch
            {
                LibretroAbi.PointerX => PointerX,
                LibretroAbi.PointerY => PointerY,
                LibretroAbi.PointerPressed => PointerPressed ? (short)1 : (short)0,
                LibretroAbi.PointerCount => (short)PointerCount,
                LibretroAbi.PointerIsOffscreen => PointerOffscreen ? (short)1 : (short)0,
                _ => 0,
            },

            _ => 0,
        };
    }

    public unsafe void SubmitVideoFrame(void* data, uint width, uint height, nuint pitch)
    {
        VideoFramesSubmitted++;
        LastFrameWidth = width;
        LastFrameHeight = height;
        LastFramePitch = pitch;

        if (data is null)
        {
            DupedFramesSubmitted++;
            return;
        }

        int rowBytes = checked((int)width * 4);
        int totalBytes = checked(rowBytes * (int)height);
        byte[] copy = new byte[totalBytes];
        byte* src = (byte*)data;
        for (int y = 0; y < (int)height; y++)
        {
            new ReadOnlySpan<byte>(src + (y * (int)pitch), rowBytes)
                .CopyTo(copy.AsSpan(y * rowBytes, rowBytes));
        }

        LastFrameBgra = copy;
    }

    public unsafe void SubmitAudioBatch(short* interleavedStereoSamples, nuint frames)
    {
        TotalAudioFramesSubmitted += frames;

        if (interleavedStereoSamples is null || frames == 0)
        {
            LastAudioPeakAbs = 0;
            return;
        }

        int sampleCount = checked((int)frames * 2);
        int peak = 0;
        for (int i = 0; i < sampleCount; i++)
        {
            int abs = Math.Abs((int)interleavedStereoSamples[i]);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        LastAudioPeakAbs = (short)Math.Min(short.MaxValue, peak);
    }

    public void Log(int level, string message) => Logs.Add((level, message));

    public void ShowOsdMessage(string message, int level = LibretroAbi.LogInfo, uint durationMs = 2500, uint priority = 1) =>
        OsdMessages.Add((message, level, durationMs, priority));

    public string? ShowNativeTextInputDialog(string title, string prompt, string initialText) =>
        NativeImeDialogHandler?.Invoke(title, prompt, initialText);
}
