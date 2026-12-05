using System.Runtime.InteropServices;

namespace Hypera.Libretro.Native;

/// <summary>
/// Exact C ABI constants and blittable structs verified against official <c>libretro-common/include/libretro.h</c>.
/// Note: C <c>bool</c> (<c>_Bool</c>) is represented explicitly as <see cref="byte"/> (0 = false, 1 = true)
/// for deterministic blittable interop under <c>[UnmanagedCallersOnly]</c>.
/// </summary>
internal static class LibretroAbi
{
    public const uint RetroApiVersion = 1;

    // Region
    public const uint RetroRegionNtsc = 0;
    public const uint RetroRegionPal = 1;

    // Device types
    public const uint RetroDeviceNone = 0;
    public const uint RetroDeviceJoypad = 1;
    public const uint RetroDeviceMouse = 2;
    public const uint RetroDeviceKeyboard = 3;
    public const uint RetroDeviceLightgun = 4;
    public const uint RetroDeviceAnalog = 5;
    public const uint RetroDevicePointer = 6;
    public const uint RetroDeviceMask = 0xFF;

    // Joypad button IDs
    public const uint JoypadB = 0;
    public const uint JoypadY = 1;
    public const uint JoypadSelect = 2;
    public const uint JoypadStart = 3;
    public const uint JoypadUp = 4;
    public const uint JoypadDown = 5;
    public const uint JoypadLeft = 6;
    public const uint JoypadRight = 7;
    public const uint JoypadA = 8;
    public const uint JoypadX = 9;
    public const uint JoypadL = 10;
    public const uint JoypadR = 11;
    public const uint JoypadL2 = 12;
    public const uint JoypadR2 = 13;
    public const uint JoypadL3 = 14;
    public const uint JoypadR3 = 15;
    public const uint JoypadMask = 256;

    // Analog stick indices and axis IDs
    public const uint AnalogIndexLeft = 0;
    public const uint AnalogIndexRight = 1;
    public const uint AnalogIdX = 0;
    public const uint AnalogIdY = 1;

    // Mouse IDs
    public const uint MouseX = 0;
    public const uint MouseY = 1;
    public const uint MouseLeft = 2;
    public const uint MouseRight = 3;
    public const uint MouseWheelUp = 4;
    public const uint MouseWheelDown = 5;
    public const uint MouseMiddle = 6;

    // Pointer IDs
    public const uint PointerX = 0;
    public const uint PointerY = 1;
    public const uint PointerPressed = 2;
    public const uint PointerCount = 3;
    public const uint PointerIsOffscreen = 15;

    // Environment commands
    public const uint EnvExperimental = 0x10000;
    public const uint EnvGetCanDupe = 3;
    public const uint EnvShutdown = 7;
    public const uint EnvGetSystemDirectory = 9;
    public const uint EnvSetPixelFormat = 10;
    public const uint EnvSetInputDescriptors = 11;
    public const uint EnvSetKeyboardCallback = 12;
    public const uint EnvGetVariable = 15;
    public const uint EnvSetVariables = 16;
    public const uint EnvGetVariableUpdate = 17;
    public const uint EnvSetSupportNoGame = 18;
    public const uint EnvGetLogInterface = 27;
    public const uint EnvGetSaveDirectory = 31;
    public const uint EnvSetSystemAvInfo = 32;
    public const uint EnvSetControllerInfo = 35;
    public const uint EnvSetGeometry = 37;
    public const uint EnvSetSerializationQuirks = 44;
    public const uint EnvGetInputBitmasks = 51 | EnvExperimental;
    public const uint EnvSetMessageExt = 60;
    public const uint EnvGetSavestateContext = 72 | EnvExperimental;

    // Pixel formats (enum retro_pixel_format)
    public const int PixelFormat0Rgb1555 = 0;
    public const int PixelFormatXrgb8888 = 1;
    public const int PixelFormatRgb565 = 2;

    // Serialization quirks (uint64_t bitmask)
    public const ulong SerializationQuirkIncomplete = 1UL << 0;
    public const ulong SerializationQuirkMustInitialize = 1UL << 1;
    public const ulong SerializationQuirkCoreVariableSize = 1UL << 2;
    public const ulong SerializationQuirkFrontVariableSize = 1UL << 3;

    // Savestate contexts (enum retro_savestate_context)
    public const int SavestateContextNormal = 0;
    public const int SavestateContextRunaheadSameInstance = 1;
    public const int SavestateContextRunaheadSameBinary = 2;
    public const int SavestateContextRollbackNetplay = 3;
    public const int SavestateContextSameInstanceManaged = 4;

    // Log levels (enum retro_log_level)
    public const int LogDebug = 0;
    public const int LogInfo = 1;
    public const int LogWarn = 2;
    public const int LogError = 3;

    // Message targets & types (retro_message_ext)
    public const int MessageTargetAll = 0;
    public const int MessageTargetOsd = 1;
    public const int MessageTargetLog = 2;

    public const int MessageTypeNotification = 0;
    public const int MessageTypeNotificationAlt = 1;
    public const int MessageTypeStatus = 2;
    public const int MessageTypeProgress = 3;

    // Key codes (enum retro_key)
    public const uint KeyUnknown = 0;
    public const uint KeyBackspace = 8;
    public const uint KeyTab = 9;
    public const uint KeyReturn = 13;
    public const uint KeyEscape = 27;
    public const uint KeySpace = 32;
    public const uint KeyDelete = 127;
    public const uint KeyKeypadEnter = 271;
    public const uint KeyUp = 273;
    public const uint KeyDown = 274;
    public const uint KeyRight = 275;
    public const uint KeyLeft = 276;
    public const uint KeyHome = 278;
    public const uint KeyEnd = 279;
    public const uint KeyPageUp = 280;
    public const uint KeyPageDown = 281;
    public const uint KeyRightShift = 303;
    public const uint KeyLeftShift = 304;
    public const uint KeyRightCtrl = 305;
    public const uint KeyLeftCtrl = 306;
    public const uint KeyRightAlt = 307;
    public const uint KeyLeftAlt = 308;

    // Key modifiers (enum retro_mod)
    public const ushort ModNone = 0x0000;
    public const ushort ModShift = 0x01;
    public const ushort ModCtrl = 0x02;
    public const ushort ModAlt = 0x04;
    public const ushort ModMeta = 0x08;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroSystemInfo
{
    public byte* LibraryName;
    public byte* LibraryVersion;
    public byte* ValidExtensions;
    public byte NeedFullpath;
    public byte BlockExtract;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RetroGameGeometry
{
    public uint BaseWidth;
    public uint BaseHeight;
    public uint MaxWidth;
    public uint MaxHeight;
    public float AspectRatio;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RetroSystemTiming
{
    public double Fps;
    public double SampleRate;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RetroSystemAvInfo
{
    public RetroGameGeometry Geometry;
    public RetroSystemTiming Timing;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroGameInfo
{
    public byte* Path;
    public void* Data;
    public nuint Size;
    public byte* Meta;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroVariable
{
    public byte* Key;
    public byte* Value;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroInputDescriptor
{
    public uint Port;
    public uint Device;
    public uint Index;
    public uint Id;
    public byte* Description;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroControllerDescription
{
    public byte* Desc;
    public uint Id;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroControllerInfo
{
    public RetroControllerDescription* Types;
    public uint NumTypes;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroKeyboardCallback
{
    public delegate* unmanaged[Cdecl]<byte, uint, uint, ushort, void> Callback;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroLogCallback
{
    public nint Log;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RetroMessageExt
{
    public byte* Msg;
    public uint Duration;
    public uint Priority;
    public int Level;
    public int Target;
    public int Type;
    public sbyte Progress;
}
