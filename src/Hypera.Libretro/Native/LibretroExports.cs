using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Hypera.Libretro.Core;

namespace Hypera.Libretro.Native;

/// <summary>
/// Standard C ABI <c>libretro</c> entry points (<c>retro_*</c>) exported via NativeAOT
/// <see cref="UnmanagedCallersOnlyAttribute"/>. Every boundary is wrapped in <c>try/catch</c> so managed
/// exceptions can never unwind across the C ABI into RetroArch.
/// </summary>
internal static unsafe class LibretroExports
{
    private static readonly NativeHostCallbacks s_host = new();
    private static HyperaLibretroCore? s_core;

    private static byte* s_libraryName;
    private static byte* s_libraryVersion;
    private static byte* s_validExtensions;

    private static void EnsureStaticStrings()
    {
        if (s_libraryName != null)
        {
            return;
        }

        string version = ResolveCoreVersion();
        s_libraryName = AllocUtf8("Hypera");
        s_libraryVersion = AllocUtf8(version);
        s_validExtensions = AllocUtf8("hep|heb|zip");
    }

    private static string ResolveCoreVersion()
    {
        AssemblyInformationalVersionAttribute? info =
            typeof(LibretroExports).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (!string.IsNullOrWhiteSpace(info?.InformationalVersion))
        {
            int plus = info.InformationalVersion.IndexOf('+');
            return plus > 0 ? info.InformationalVersion[..plus] : info.InformationalVersion;
        }

        return typeof(LibretroExports).Assembly.GetName().Version?.ToString(3) ?? "4.1.0";
    }

    private static byte* AllocUtf8(string text) => (byte*)Marshal.StringToCoTaskMemUTF8(text);

    private static HyperaLibretroCore GetOrCreateCore()
    {
        if (s_core is null)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            s_core = new HyperaLibretroCore(s_host);
        }

        return s_core;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnRetroKeyboardEvent(byte down, uint keycode, uint character, ushort modifiers)
    {
        try
        {
            s_core?.EnqueueKeyboardEvent(down != 0, keycode, character, modifiers);
        }
        catch (Exception ex)
        {
            s_host.Log(LibretroAbi.LogError, $"[Hypera] Keyboard callback error: {ex.Message}");
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_api_version", CallConvs = [typeof(CallConvCdecl)])]
    public static uint RetroApiVersion() => LibretroAbi.RetroApiVersion;

    [UnmanagedCallersOnly(EntryPoint = "retro_set_environment", CallConvs = [typeof(CallConvCdecl)])]
    public static void RetroSetEnvironment(delegate* unmanaged[Cdecl]<uint, void*, byte> cb)
    {
        try
        {
            delegate* unmanaged[Cdecl]<uint> selfAddr = &RetroApiVersion;
            NativeLibraryBootstrap.EnsureInitialized((nint)selfAddr);

            s_host.SetEnvironment(cb);
            NativeLibraryBootstrap.SetSystemDirectory(s_host.GetSystemDirectory());

            byte noGame = 0;
            if (cb != null)
            {
                cb(LibretroAbi.EnvSetSupportNoGame, &noGame);
            }

            s_host.RegisterCoreOptions(CoreOptions.Definitions);
            s_host.RegisterControllerInfo();
        }
        catch (Exception ex)
        {
            s_host.Log(LibretroAbi.LogError, $"[Hypera] retro_set_environment failed: {ex.Message}");
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_set_video_refresh", CallConvs = [typeof(CallConvCdecl)])]
    public static void RetroSetVideoRefresh(delegate* unmanaged[Cdecl]<void*, uint, uint, nuint, void> cb) =>
        s_host.SetVideoRefresh(cb);

    [UnmanagedCallersOnly(EntryPoint = "retro_set_audio_sample", CallConvs = [typeof(CallConvCdecl)])]
    public static void RetroSetAudioSample(delegate* unmanaged[Cdecl]<short, short, void> cb) =>
        s_host.SetAudioSample(cb);

    [UnmanagedCallersOnly(EntryPoint = "retro_set_audio_sample_batch", CallConvs = [typeof(CallConvCdecl)])]
    public static void RetroSetAudioSampleBatch(delegate* unmanaged[Cdecl]<short*, nuint, nuint> cb) =>
        s_host.SetAudioSampleBatch(cb);

    [UnmanagedCallersOnly(EntryPoint = "retro_set_input_poll", CallConvs = [typeof(CallConvCdecl)])]
    public static void RetroSetInputPoll(delegate* unmanaged[Cdecl]<void> cb) =>
        s_host.SetInputPoll(cb);

    [UnmanagedCallersOnly(EntryPoint = "retro_set_input_state", CallConvs = [typeof(CallConvCdecl)])]
    public static void RetroSetInputState(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> cb) =>
        s_host.SetInputState(cb);

    [UnmanagedCallersOnly(EntryPoint = "retro_get_system_info", CallConvs = [typeof(CallConvCdecl)])]
    public static void RetroGetSystemInfo(RetroSystemInfo* info)
    {
        if (info == null)
        {
            return;
        }

        try
        {
            EnsureStaticStrings();
            info->LibraryName = s_libraryName;
            info->LibraryVersion = s_libraryVersion;
            info->ValidExtensions = s_validExtensions;
            info->NeedFullpath = 1;
            info->BlockExtract = 1;
        }
        catch
        {
            // Keep pointers safe even on unexpected failure.
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_init", CallConvs = [typeof(CallConvCdecl)])]
    public static void RetroInit()
    {
        try
        {
            delegate* unmanaged[Cdecl]<uint> selfAddr = &RetroApiVersion;
            NativeLibraryBootstrap.EnsureInitialized((nint)selfAddr);
            NativeLibraryBootstrap.SetSystemDirectory(s_host.GetSystemDirectory());

            s_host.QueryCapabilities();
            s_host.RegisterKeyboardCallback(&OnRetroKeyboardEvent);
            GetOrCreateCore().Initialize();
        }
        catch (Exception ex)
        {
            s_host.Log(LibretroAbi.LogError, $"[Hypera] retro_init failed: {ex}");
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_deinit", CallConvs = [typeof(CallConvCdecl)])]
    public static void RetroDeinit()
    {
        try
        {
            s_core?.Dispose();
            s_core = null;
        }
        catch (Exception ex)
        {
            s_host.Log(LibretroAbi.LogError, $"[Hypera] retro_deinit error: {ex.Message}");
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_get_system_av_info", CallConvs = [typeof(CallConvCdecl)])]
    public static void RetroGetSystemAvInfo(RetroSystemAvInfo* info)
    {
        if (info == null)
        {
            return;
        }

        try
        {
            *info = GetOrCreateCore().GetSystemAvInfo();
        }
        catch
        {
            info->Geometry = new RetroGameGeometry
            {
                BaseWidth = 800,
                BaseHeight = 600,
                MaxWidth = 1920,
                MaxHeight = 1080,
                AspectRatio = 800f / 600f,
            };
            info->Timing = new RetroSystemTiming
            {
                Fps = HyperaLibretroCore.TargetFps,
                SampleRate = HyperaLibretroCore.AudioSampleRate,
            };
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_set_controller_port_device", CallConvs = [typeof(CallConvCdecl)])]
    public static void RetroSetControllerPortDevice(uint port, uint device)
    {
        try
        {
            s_core?.SetControllerPortDevice(port, device);
        }
        catch (Exception ex)
        {
            s_host.Log(LibretroAbi.LogWarn, $"[Hypera] retro_set_controller_port_device error: {ex.Message}");
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_load_game", CallConvs = [typeof(CallConvCdecl)])]
    public static byte RetroLoadGame(RetroGameInfo* game)
    {
        try
        {
            if (game == null || game->Path == null)
            {
                s_host.Log(LibretroAbi.LogError, "[Hypera] retro_load_game requires a valid file path (need_fullpath=true).");
                return 0;
            }

            string? path = Marshal.PtrToStringUTF8((nint)game->Path);
            if (string.IsNullOrWhiteSpace(path))
            {
                s_host.Log(LibretroAbi.LogError, "[Hypera] retro_load_game received an empty path.");
                return 0;
            }

            s_host.RegisterKeyboardCallback(&OnRetroKeyboardEvent);
            bool ok = GetOrCreateCore().LoadGame(path);
            return ok ? (byte)1 : (byte)0;
        }
        catch (Exception ex)
        {
            s_host.Log(LibretroAbi.LogError, $"[Hypera] retro_load_game failed: {ex}");
            s_host.ShowOsdMessage($"Hypera load failed: {ex.Message}", LibretroAbi.LogError, 4500, 3);
            return 0;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_load_game_special", CallConvs = [typeof(CallConvCdecl)])]
    public static byte RetroLoadGameSpecial(uint gameType, RetroGameInfo* info, nuint numInfo) => 0;

    [UnmanagedCallersOnly(EntryPoint = "retro_unload_game", CallConvs = [typeof(CallConvCdecl)])]
    public static void RetroUnloadGame()
    {
        try
        {
            s_core?.UnloadGame();
        }
        catch (Exception ex)
        {
            s_host.Log(LibretroAbi.LogError, $"[Hypera] retro_unload_game error: {ex.Message}");
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_reset", CallConvs = [typeof(CallConvCdecl)])]
    public static void RetroReset()
    {
        try
        {
            s_core?.Reset();
        }
        catch (Exception ex)
        {
            s_host.Log(LibretroAbi.LogError, $"[Hypera] retro_reset failed: {ex.Message}");
            s_host.ShowOsdMessage($"Hypera reset failed: {ex.Message}", LibretroAbi.LogError, 3500, 2);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_run", CallConvs = [typeof(CallConvCdecl)])]
    public static void RetroRun()
    {
        try
        {
            s_core?.RunFrame();
        }
        catch (Exception ex)
        {
            s_host.Log(LibretroAbi.LogError, $"[Hypera] retro_run error: {ex}");
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_serialize_size", CallConvs = [typeof(CallConvCdecl)])]
    public static nuint RetroSerializeSize()
    {
        try
        {
            return s_core is { } core ? core.GetSerializeSize() : 0;
        }
        catch (Exception ex)
        {
            s_host.Log(LibretroAbi.LogError, $"[Hypera] retro_serialize_size error: {ex.Message}");
            return 0;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_serialize", CallConvs = [typeof(CallConvCdecl)])]
    public static byte RetroSerialize(void* data, nuint len)
    {
        try
        {
            if (s_core is null || data == null || len == 0 || len > int.MaxValue)
            {
                return 0;
            }

            var destination = new Span<byte>(data, (int)len);
            return s_core.Serialize(destination) ? (byte)1 : (byte)0;
        }
        catch (Exception ex)
        {
            s_host.Log(LibretroAbi.LogError, $"[Hypera] retro_serialize error: {ex.Message}");
            return 0;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_unserialize", CallConvs = [typeof(CallConvCdecl)])]
    public static byte RetroUnserialize(void* data, nuint len)
    {
        try
        {
            if (s_core is null || data == null || len == 0 || len > int.MaxValue)
            {
                return 0;
            }

            var source = new ReadOnlySpan<byte>(data, (int)len);
            return s_core.Unserialize(source) ? (byte)1 : (byte)0;
        }
        catch (Exception ex)
        {
            s_host.Log(LibretroAbi.LogError, $"[Hypera] retro_unserialize error: {ex.Message}");
            return 0;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_cheat_reset", CallConvs = [typeof(CallConvCdecl)])]
    public static void RetroCheatReset()
    {
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_cheat_set", CallConvs = [typeof(CallConvCdecl)])]
    public static void RetroCheatSet(uint index, byte enabled, byte* code)
    {
    }

    [UnmanagedCallersOnly(EntryPoint = "retro_get_region", CallConvs = [typeof(CallConvCdecl)])]
    public static uint RetroGetRegion() => LibretroAbi.RetroRegionNtsc;

    [UnmanagedCallersOnly(EntryPoint = "retro_get_memory_data", CallConvs = [typeof(CallConvCdecl)])]
    public static void* RetroGetMemoryData(uint id) => null;

    [UnmanagedCallersOnly(EntryPoint = "retro_get_memory_size", CallConvs = [typeof(CallConvCdecl)])]
    public static nuint RetroGetMemorySize(uint id) => 0;

    /// <summary>
    /// Unmanaged function-pointer implementation of <see cref="ILibretroHostCallbacks"/>.
    /// Keeps all C descriptor / variable arrays pinned in unmanaged memory for the lifetime of the module.
    /// </summary>
    private sealed class NativeHostCallbacks : ILibretroHostCallbacks
    {
        private delegate* unmanaged[Cdecl]<uint, void*, byte> _envCb;
        private delegate* unmanaged[Cdecl]<void*, uint, uint, nuint, void> _videoCb;
        private delegate* unmanaged[Cdecl]<short, short, void> _audioSampleCb;
        private delegate* unmanaged[Cdecl]<short*, nuint, nuint> _audioBatchCb;
        private delegate* unmanaged[Cdecl]<void> _inputPollCb;
        private delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> _inputStateCb;
        private delegate* unmanaged[Cdecl]<int, byte*, byte*, void> _logPrintfCb;

        private RetroVariable* _pinnedVariables;
        private RetroInputDescriptor* _pinnedInputDescriptors;
        private RetroControllerDescription* _pinnedControllerDescs;
        private RetroControllerInfo* _pinnedControllerInfos;
        private byte* _logFormatString;

        public bool CanDupe { get; private set; }
        public bool SupportsInputBitmasks { get; private set; }

        public void SetEnvironment(delegate* unmanaged[Cdecl]<uint, void*, byte> cb)
        {
            _envCb = cb;
            _logPrintfCb = null;
            if (cb != null)
            {
                RetroLogCallback logCb = default;
                if (cb(LibretroAbi.EnvGetLogInterface, &logCb) != 0 && logCb.Log != nint.Zero)
                {
                    _logPrintfCb = (delegate* unmanaged[Cdecl]<int, byte*, byte*, void>)logCb.Log;
                    if (_logFormatString == null)
                    {
                        _logFormatString = AllocUtf8("%s\n");
                    }
                }
            }
        }

        public void SetVideoRefresh(delegate* unmanaged[Cdecl]<void*, uint, uint, nuint, void> cb) => _videoCb = cb;
        public void SetAudioSample(delegate* unmanaged[Cdecl]<short, short, void> cb) => _audioSampleCb = cb;
        public void SetAudioSampleBatch(delegate* unmanaged[Cdecl]<short*, nuint, nuint> cb) => _audioBatchCb = cb;
        public void SetInputPoll(delegate* unmanaged[Cdecl]<void> cb) => _inputPollCb = cb;
        public void SetInputState(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> cb) => _inputStateCb = cb;

        public void QueryCapabilities()
        {
            CanDupe = false;
            SupportsInputBitmasks = false;
            if (_envCb == null)
            {
                return;
            }

            byte dupe = 0;
            if (_envCb(LibretroAbi.EnvGetCanDupe, &dupe) != 0)
            {
                CanDupe = dupe != 0;
            }

            SupportsInputBitmasks = _envCb(LibretroAbi.EnvGetInputBitmasks, null) != 0;
        }

        public void RegisterKeyboardCallback(delegate* unmanaged[Cdecl]<byte, uint, uint, ushort, void> callback)
        {
            if (_envCb == null || callback == null)
            {
                return;
            }

            var kb = new RetroKeyboardCallback { Callback = callback };
            _envCb(LibretroAbi.EnvSetKeyboardCallback, &kb);
        }

        public string? GetSystemDirectory() => GetDirectory(LibretroAbi.EnvGetSystemDirectory);
        public string? GetSaveDirectory() => GetDirectory(LibretroAbi.EnvGetSaveDirectory);

        private string? GetDirectory(uint envCmd)
        {
            if (_envCb == null)
            {
                return null;
            }

            byte* dirPtr = null;
            if (_envCb(envCmd, &dirPtr) == 0 || dirPtr == null)
            {
                return null;
            }

            return Marshal.PtrToStringUTF8((nint)dirPtr);
        }

        public string? GetVariable(string key)
        {
            if (_envCb == null || string.IsNullOrEmpty(key))
            {
                return null;
            }

            byte* keyPtr = AllocUtf8(key);
            try
            {
                var query = new RetroVariable { Key = keyPtr, Value = null };
                if (_envCb(LibretroAbi.EnvGetVariable, &query) == 0 || query.Value == null)
                {
                    return null;
                }

                return Marshal.PtrToStringUTF8((nint)query.Value);
            }
            finally
            {
                Marshal.FreeCoTaskMem((nint)keyPtr);
            }
        }

        public bool CheckVariablesUpdated()
        {
            if (_envCb == null)
            {
                return false;
            }

            byte updated = 0;
            return _envCb(LibretroAbi.EnvGetVariableUpdate, &updated) != 0 && updated != 0;
        }

        public bool SetPixelFormat(int pixelFormat)
        {
            if (_envCb == null)
            {
                return false;
            }

            int fmt = pixelFormat;
            return _envCb(LibretroAbi.EnvSetPixelFormat, &fmt) != 0;
        }

        public void SetSerializationQuirks(ulong quirks)
        {
            if (_envCb == null)
            {
                return;
            }

            ulong value = quirks;
            _envCb(LibretroAbi.EnvSetSerializationQuirks, &value);
        }

        public int GetSavestateContext()
        {
            if (_envCb == null)
            {
                return LibretroAbi.SavestateContextNormal;
            }

            int context = LibretroAbi.SavestateContextNormal;
            return _envCb(LibretroAbi.EnvGetSavestateContext, &context) != 0
                ? context
                : LibretroAbi.SavestateContextNormal;
        }

        public void SetGeometry(uint baseWidth, uint baseHeight, float aspectRatio)
        {
            if (_envCb == null)
            {
                return;
            }

            var geom = new RetroGameGeometry
            {
                BaseWidth = baseWidth,
                BaseHeight = baseHeight,
                MaxWidth = baseWidth,
                MaxHeight = baseHeight,
                AspectRatio = aspectRatio,
            };
            _envCb(LibretroAbi.EnvSetGeometry, &geom);
        }

        public void SetSystemAvInfo(
            uint baseWidth,
            uint baseHeight,
            uint maxWidth,
            uint maxHeight,
            float aspectRatio,
            double fps,
            double sampleRate)
        {
            if (_envCb == null)
            {
                return;
            }

            var av = new RetroSystemAvInfo
            {
                Geometry = new RetroGameGeometry
                {
                    BaseWidth = baseWidth,
                    BaseHeight = baseHeight,
                    MaxWidth = maxWidth,
                    MaxHeight = maxHeight,
                    AspectRatio = aspectRatio,
                },
                Timing = new RetroSystemTiming
                {
                    Fps = fps,
                    SampleRate = sampleRate,
                },
            };
            _envCb(LibretroAbi.EnvSetSystemAvInfo, &av);
        }

        public void RegisterCoreOptions(IReadOnlyList<CoreOptionDefinition> definitions)
        {
            if (_envCb == null)
            {
                return;
            }

            if (_pinnedVariables == null)
            {
                int count = definitions.Count;
                _pinnedVariables = (RetroVariable*)NativeMemory.AllocZeroed((nuint)(count + 1), (nuint)sizeof(RetroVariable));
                for (int i = 0; i < count; i++)
                {
                    _pinnedVariables[i].Key = AllocUtf8(definitions[i].Key);
                    _pinnedVariables[i].Value = AllocUtf8(definitions[i].DescriptionAndValues);
                }
            }

            _envCb(LibretroAbi.EnvSetVariables, _pinnedVariables);
        }

        public void RegisterInputDescriptors()
        {
            if (_envCb == null)
            {
                return;
            }

            if (_pinnedInputDescriptors == null)
            {
                (uint Device, uint Index, uint Id, string Desc)[] items =
                [
                    (LibretroAbi.RetroDeviceJoypad, 0, LibretroAbi.JoypadUp, "Navigate Up / OSK Up"),
                    (LibretroAbi.RetroDeviceJoypad, 0, LibretroAbi.JoypadDown, "Navigate Down / OSK Down"),
                    (LibretroAbi.RetroDeviceJoypad, 0, LibretroAbi.JoypadLeft, "Navigate Left / OSK Left"),
                    (LibretroAbi.RetroDeviceJoypad, 0, LibretroAbi.JoypadRight, "Navigate Right / OSK Right"),
                    (LibretroAbi.RetroDeviceJoypad, 0, LibretroAbi.JoypadA, "Confirm / Click / Advance"),
                    (LibretroAbi.RetroDeviceJoypad, 0, LibretroAbi.JoypadB, "Right-Click / Hold Skip / Cancel"),
                    (LibretroAbi.RetroDeviceJoypad, 0, LibretroAbi.JoypadX, "Undo Last Turn"),
                    (LibretroAbi.RetroDeviceJoypad, 0, LibretroAbi.JoypadY, "Toggle Cursor Mode / OSK Backspace"),
                    (LibretroAbi.RetroDeviceJoypad, 0, LibretroAbi.JoypadL, "Scroll Log Up"),
                    (LibretroAbi.RetroDeviceJoypad, 0, LibretroAbi.JoypadL2, "Scroll Log Down"),
                    (LibretroAbi.RetroDeviceJoypad, 0, LibretroAbi.JoypadR, "Hold to Fast-Forward Skip"),
                    (LibretroAbi.RetroDeviceJoypad, 0, LibretroAbi.JoypadR2, "Hold to Fast-Forward Skip"),
                    (LibretroAbi.RetroDeviceJoypad, 0, LibretroAbi.JoypadSelect, "Toggle On-Screen Keyboard"),
                    (LibretroAbi.RetroDeviceJoypad, 0, LibretroAbi.JoypadStart, "Submit Input / Enter"),
                    (LibretroAbi.RetroDeviceAnalog, LibretroAbi.AnalogIndexLeft, LibretroAbi.AnalogIdX, "Virtual Cursor X"),
                    (LibretroAbi.RetroDeviceAnalog, LibretroAbi.AnalogIndexLeft, LibretroAbi.AnalogIdY, "Virtual Cursor Y"),
                    (LibretroAbi.RetroDeviceAnalog, LibretroAbi.AnalogIndexRight, LibretroAbi.AnalogIdY, "Scroll History"),
                ];

                _pinnedInputDescriptors = (RetroInputDescriptor*)NativeMemory.AllocZeroed(
                    (nuint)(items.Length + 1),
                    (nuint)sizeof(RetroInputDescriptor));

                for (int i = 0; i < items.Length; i++)
                {
                    _pinnedInputDescriptors[i] = new RetroInputDescriptor
                    {
                        Port = 0,
                        Device = items[i].Device,
                        Index = items[i].Index,
                        Id = items[i].Id,
                        Description = AllocUtf8(items[i].Desc),
                    };
                }
            }

            _envCb(LibretroAbi.EnvSetInputDescriptors, _pinnedInputDescriptors);
        }

        public void RegisterControllerInfo()
        {
            if (_envCb == null)
            {
                return;
            }

            if (_pinnedControllerInfos == null)
            {
                _pinnedControllerDescs = (RetroControllerDescription*)NativeMemory.AllocZeroed(
                    3,
                    (nuint)sizeof(RetroControllerDescription));
                _pinnedControllerDescs[0] = new RetroControllerDescription { Desc = AllocUtf8("Hypera Gamepad + Pointer"), Id = LibretroAbi.RetroDeviceJoypad };
                _pinnedControllerDescs[1] = new RetroControllerDescription { Desc = AllocUtf8("Keyboard + Mouse"), Id = LibretroAbi.RetroDeviceKeyboard };
                _pinnedControllerDescs[2] = new RetroControllerDescription { Desc = AllocUtf8("None"), Id = LibretroAbi.RetroDeviceNone };

                _pinnedControllerInfos = (RetroControllerInfo*)NativeMemory.AllocZeroed(
                    2,
                    (nuint)sizeof(RetroControllerInfo));
                _pinnedControllerInfos[0] = new RetroControllerInfo { Types = _pinnedControllerDescs, NumTypes = 3 };
                _pinnedControllerInfos[1] = new RetroControllerInfo { Types = null, NumTypes = 0 };
            }

            _envCb(LibretroAbi.EnvSetControllerInfo, _pinnedControllerInfos);
        }

        public void PollInput()
        {
            if (_inputPollCb != null)
            {
                _inputPollCb();
            }
        }

        public short GetInputState(uint port, uint device, uint index, uint id) =>
            _inputStateCb != null ? _inputStateCb(port, device, index, id) : (short)0;

        public void SubmitVideoFrame(void* data, uint width, uint height, nuint pitch)
        {
            if (_videoCb != null)
            {
                _videoCb(data, width, height, pitch);
            }
        }

        public void SubmitAudioBatch(short* interleavedStereoSamples, nuint frames)
        {
            if (frames == 0 || interleavedStereoSamples == null)
            {
                return;
            }

            if (_audioBatchCb != null)
            {
                _audioBatchCb(interleavedStereoSamples, frames);
            }
            else if (_audioSampleCb != null)
            {
                for (nuint i = 0; i < frames; i++)
                {
                    _audioSampleCb(interleavedStereoSamples[i * 2], interleavedStereoSamples[(i * 2) + 1]);
                }
            }
        }

        public void Log(int level, string message)
        {
            if (_logPrintfCb == null || string.IsNullOrEmpty(message))
            {
                return;
            }

            byte* msgPtr = AllocUtf8(message);
            try
            {
                _logPrintfCb(level, _logFormatString, msgPtr);
            }
            finally
            {
                Marshal.FreeCoTaskMem((nint)msgPtr);
            }
        }

        public void ShowOsdMessage(string message, int level = LibretroAbi.LogInfo, uint durationMs = 2500, uint priority = 1)
        {
            if (_envCb == null || string.IsNullOrEmpty(message))
            {
                return;
            }

            byte* msgPtr = AllocUtf8(message);
            try
            {
                var ext = new RetroMessageExt
                {
                    Msg = msgPtr,
                    Duration = durationMs,
                    Priority = priority,
                    Level = level,
                    Target = LibretroAbi.MessageTargetOsd,
                    Type = LibretroAbi.MessageTypeNotification,
                    Progress = -1,
                };
                if (_envCb(LibretroAbi.EnvSetMessageExt, &ext) == 0)
                {
                    Log(level, message);
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem((nint)msgPtr);
            }
        }

        public string? ShowNativeTextInputDialog(string title, string prompt, string initialText) =>
            Win32TextInputDialog.Show(title, prompt, initialText);
    }
}
