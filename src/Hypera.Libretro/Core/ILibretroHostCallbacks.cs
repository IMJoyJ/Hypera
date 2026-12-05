using Hypera.Libretro.Native;

namespace Hypera.Libretro.Core;

/// <summary>
/// Managed abstraction over libretro frontend callbacks so <see cref="HyperaLibretroCore"/> can be
/// driven both by native RetroArch function pointers and by deterministic in-process xUnit tests.
/// </summary>
public interface ILibretroHostCallbacks
{
    bool CanDupe { get; }
    bool SupportsInputBitmasks { get; }

    string? GetSystemDirectory();
    string? GetSaveDirectory();
    string? GetVariable(string key);
    bool CheckVariablesUpdated();

    bool SetPixelFormat(int pixelFormat);
    void SetSerializationQuirks(ulong quirks);
    int GetSavestateContext();
    void SetGeometry(uint baseWidth, uint baseHeight, float aspectRatio);
    void SetSystemAvInfo(uint baseWidth, uint baseHeight, uint maxWidth, uint maxHeight, float aspectRatio, double fps, double sampleRate);

    void RegisterCoreOptions(IReadOnlyList<CoreOptionDefinition> definitions);
    void RegisterInputDescriptors();
    void RegisterControllerInfo();

    void PollInput();
    short GetInputState(uint port, uint device, uint index, uint id);

    unsafe void SubmitVideoFrame(void* data, uint width, uint height, nuint pitch);
    unsafe void SubmitAudioBatch(short* interleavedStereoSamples, nuint frames);

    void Log(int level, string message);
    void ShowOsdMessage(string message, int level = LibretroAbi.LogInfo, uint durationMs = 2500, uint priority = 1);

    /// <summary>
    /// Optional override for showing the platform native text-input popup (Windows IME dialog).
    /// Returns the submitted string, or <see langword="null"/> when cancelled/unavailable.
    /// </summary>
    string? ShowNativeTextInputDialog(string title, string prompt, string initialText);
}
