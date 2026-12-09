param(
    [Parameter(Mandatory = $true)]
    [string]$RawPublishDir,

    [Parameter(Mandatory = $true)]
    [string]$StageDir,

    [string]$ExpectedVersion = "",

    [switch]$IncludeRootDocs
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$rawDir = (Resolve-Path $RawPublishDir).Path

$requiredCore = "hypera_libretro.dll"
$requiredInfo = "hypera_libretro.info"
$companions = @(
    "libSkiaSharp.dll",
    "libHarfBuzzSharp.dll",
    "e_sqlite3.dll"
)

foreach ($file in @($requiredCore, $requiredInfo) + $companions) {
    $candidate = Join-Path $rawDir $file
    if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
        throw "Missing required NativeAOT publish output: $candidate"
    }
}

$stageFull = [System.IO.Path]::GetFullPath($StageDir)
if (Test-Path -LiteralPath $stageFull) {
    Remove-Item -LiteralPath $stageFull -Recurse -Force
}

$coresDir = Join-Path $stageFull "cores"
$companionDir = Join-Path $coresDir "hypera"
$infoDir = Join-Path $stageFull "info"
$configDir = Join-Path $stageFull "config\Hypera"

New-Item -ItemType Directory -Path $companionDir, $infoDir, $configDir -Force | Out-Null

Copy-Item -LiteralPath (Join-Path $rawDir $requiredCore) -Destination (Join-Path $coresDir $requiredCore) -Force
foreach ($dll in $companions) {
    Copy-Item -LiteralPath (Join-Path $rawDir $dll) -Destination (Join-Path $companionDir $dll) -Force
}

$infoText = [System.IO.File]::ReadAllText((Join-Path $rawDir $requiredInfo), $utf8NoBom)
if (-not [string]::IsNullOrWhiteSpace($ExpectedVersion)) {
    $pattern = '(?m)^display_version\s*=\s*"[^"]*"'
    if ($infoText -notmatch $pattern) {
        throw "hypera_libretro.info does not contain a display_version line."
    }
    $infoText = [regex]::Replace($infoText, $pattern, "display_version = `"$ExpectedVersion`"")
}
[System.IO.File]::WriteAllText((Join-Path $infoDir $requiredInfo), $infoText, $utf8NoBom)

# Recommended per-core override: global RetroArch rewind triggers 400-500 ms .hss captures on large games.
[System.IO.File]::WriteAllText((Join-Path $configDir "Hypera.cfg"), "rewind_enable = `"false`"`n", $utf8NoBom)

if ($IncludeRootDocs) {
    Copy-Item -LiteralPath (Join-Path $repoRoot "src\Hypera.Libretro\README.md") -Destination (Join-Path $stageFull "README.libretro.md") -Force
    foreach ($doc in @("LICENSE", "THIRD-PARTY-NOTICES.txt", "README.md", "README.ja.md")) {
        Copy-Item -LiteralPath (Join-Path $repoRoot $doc) -Destination (Join-Path $stageFull $doc) -Force
    }
}

$straySymbols = Get-ChildItem -LiteralPath $stageFull -Recurse -File | Where-Object { $_.Extension -in @(".pdb", ".xml") }
if ($straySymbols) {
    $names = ($straySymbols | ForEach-Object { $_.FullName }) -join ", "
    throw "Unexpected symbol/doc files in staged libretro tree: $names"
}

$tempBase = if (-not [string]::IsNullOrWhiteSpace($env:RUNNER_TEMP)) { $env:RUNNER_TEMP } else { [System.IO.Path]::GetTempPath() }
$workRoot = Join-Path $tempBase ("hypera_libretro_ci_smoke_" + [guid]::NewGuid().ToString("N"))

try {
    $gameErbDir = Join-Path $workRoot "game\ERB"
    $smokeProjDir = Join-Path $workRoot "AbiSmoke"
    $saveDir = Join-Path $workRoot "saves"
    $sysDir = Join-Path $workRoot "system"
    $hepPath = Join-Path $workRoot "smoke.hep"

    New-Item -ItemType Directory -Path $gameErbDir, $smokeProjDir, $saveDir, $sysDir -Force | Out-Null

    $erb = @"
@SYSTEM_TITLE
FLAG:0 = 0
JUMP MAIN_MENU

@MAIN_MENU
PRINTL Hypera Libretro CI Smoke
PRINTBUTTON "[0] Increment", 0
PRINTL
PRINTBUTTON "[1] Quit", 1
PRINTL
INPUT
IF RESULT == 0
    FLAG:0 += 1
    PRINTFORML Counter: {FLAG:0}
    RESTART
ENDIF
QUIT
"@
    [System.IO.File]::WriteAllText((Join-Path $gameErbDir "Title.erb"), $erb, $utf8NoBom)

    $cliProj = Join-Path $repoRoot "src\Hypera.Cli\Hypera.Cli.csproj"
    & dotnet run --project $cliProj -c Release -- pack (Join-Path $workRoot "game") -o $hepPath
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $hepPath) -or (Get-Item -LiteralPath $hepPath).Length -le 0) {
        throw "Failed to pack smoke.hep (exit=$LASTEXITCODE)."
    }

    $csproj = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
  </PropertyGroup>
</Project>
"@
    [System.IO.File]::WriteAllText((Join-Path $smokeProjDir "AbiSmoke.csproj"), $csproj, $utf8NoBom)

    $programCs = @'
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

internal static unsafe class Program
{
    private static readonly string[] RequiredExports =
    {
        "retro_api_version",
        "retro_set_environment",
        "retro_set_video_refresh",
        "retro_set_audio_sample",
        "retro_set_audio_sample_batch",
        "retro_set_input_poll",
        "retro_set_input_state",
        "retro_get_system_info",
        "retro_init",
        "retro_deinit",
        "retro_get_system_av_info",
        "retro_set_controller_port_device",
        "retro_load_game",
        "retro_load_game_special",
        "retro_unload_game",
        "retro_reset",
        "retro_run",
        "retro_serialize_size",
        "retro_serialize",
        "retro_unserialize",
        "retro_cheat_reset",
        "retro_cheat_set",
        "retro_get_region",
        "retro_get_memory_data",
        "retro_get_memory_size",
    };

    public static int Main(string[] args)
    {
        string dllPath = args[0];
        string hepPath = args[1];
        string saveDir = args[2];
        string sysDir = args[3];
        string expectedVersion = args.Length > 4 ? args[4] : "";

        Directory.CreateDirectory(saveDir);
        Directory.CreateDirectory(sysDir);
        State.SaveDirPtr = (byte*)Marshal.StringToCoTaskMemUTF8(saveDir);
        State.SysDirPtr = (byte*)Marshal.StringToCoTaskMemUTF8(sysDir);

        try
        {
            RunCycle(dllPath, hepPath, expectedVersion, cycle: 1);
            // Second full LoadLibrary -> FreeLibrary cycle verifies GET_MODULE_HANDLE_EX_FLAG_PIN.
            RunCycle(dllPath, hepPath, expectedVersion, cycle: 2);
            Console.WriteLine("LIBRETRO_NATIVE_ABI_SMOKE_PASSED");
            return 0;
        }
        finally
        {
            Marshal.FreeCoTaskMem((nint)State.SaveDirPtr);
            Marshal.FreeCoTaskMem((nint)State.SysDirPtr);
        }
    }

    private static void RunCycle(string dllPath, string hepPath, string expectedVersion, int cycle)
    {
        State.Reset();
        nint lib = NativeLibrary.Load(dllPath);
        try
        {
            foreach (string symbol in RequiredExports)
            {
                if (!NativeLibrary.TryGetExport(lib, symbol, out nint addr) || addr == 0)
                    throw new InvalidOperationException($"Missing required export: {symbol}");
            }

            var apiVersion = (delegate* unmanaged[Cdecl]<uint>)NativeLibrary.GetExport(lib, "retro_api_version");
            var setEnv = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<uint, void*, byte>, void>)NativeLibrary.GetExport(lib, "retro_set_environment");
            var setVideo = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<void*, uint, uint, nuint, void>, void>)NativeLibrary.GetExport(lib, "retro_set_video_refresh");
            var setAudioSample = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<short, short, void>, void>)NativeLibrary.GetExport(lib, "retro_set_audio_sample");
            var setAudioBatch = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<short*, nuint, nuint>, void>)NativeLibrary.GetExport(lib, "retro_set_audio_sample_batch");
            var setInputPoll = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<void>, void>)NativeLibrary.GetExport(lib, "retro_set_input_poll");
            var setInputState = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short>, void>)NativeLibrary.GetExport(lib, "retro_set_input_state");
            var getSysInfo = (delegate* unmanaged[Cdecl]<SysInfo*, void>)NativeLibrary.GetExport(lib, "retro_get_system_info");
            var init = (delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(lib, "retro_init");
            var deinit = (delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(lib, "retro_deinit");
            var loadGame = (delegate* unmanaged[Cdecl]<GameInfo*, byte>)NativeLibrary.GetExport(lib, "retro_load_game");
            var loadGameSpecial = (delegate* unmanaged[Cdecl]<uint, GameInfo*, nuint, byte>)NativeLibrary.GetExport(lib, "retro_load_game_special");
            var unloadGame = (delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(lib, "retro_unload_game");
            var getAvInfo = (delegate* unmanaged[Cdecl]<AvInfo*, void>)NativeLibrary.GetExport(lib, "retro_get_system_av_info");
            var run = (delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(lib, "retro_run");
            var serSize = (delegate* unmanaged[Cdecl]<nuint>)NativeLibrary.GetExport(lib, "retro_serialize_size");
            var ser = (delegate* unmanaged[Cdecl]<void*, nuint, byte>)NativeLibrary.GetExport(lib, "retro_serialize");
            var unser = (delegate* unmanaged[Cdecl]<void*, nuint, byte>)NativeLibrary.GetExport(lib, "retro_unserialize");
            var getRegion = (delegate* unmanaged[Cdecl]<uint>)NativeLibrary.GetExport(lib, "retro_get_region");
            var getMemSize = (delegate* unmanaged[Cdecl]<uint, nuint>)NativeLibrary.GetExport(lib, "retro_get_memory_size");

            if (apiVersion() != 1)
                throw new InvalidOperationException($"Unexpected retro_api_version: {apiVersion()}");
            if (getRegion() != 0)
                throw new InvalidOperationException($"Unexpected retro_get_region: {getRegion()}");
            if (getMemSize(0) != 0)
                throw new InvalidOperationException($"Unexpected retro_get_memory_size(0): {getMemSize(0)}");
            if (loadGameSpecial(0, null, 0) != 0)
                throw new InvalidOperationException("retro_load_game_special should return 0");

            SysInfo si = default;
            getSysInfo(&si);
            string name = Marshal.PtrToStringUTF8((nint)si.Name) ?? "";
            string ver = Marshal.PtrToStringUTF8((nint)si.Version) ?? "";
            string exts = Marshal.PtrToStringUTF8((nint)si.Exts) ?? "";
            if (name != "Hypera" || exts != "hep|heb|zip" || si.NeedFullpath != 1 || si.BlockExtract != 1)
                throw new InvalidOperationException($"Bad SysInfo: name='{name}' ver='{ver}' exts='{exts}' fp={si.NeedFullpath} be={si.BlockExtract}");
            if (!string.IsNullOrWhiteSpace(expectedVersion) && ver != expectedVersion)
                throw new InvalidOperationException($"Expected library_version '{expectedVersion}', got '{ver}'");

            setEnv(&State.EnvCb);
            setVideo(&State.VideoCb);
            setAudioSample(&State.AudioSampleCb);
            setAudioBatch(&State.AudioBatchCb);
            setInputPoll(&State.InputPollCb);
            setInputState(&State.InputStateCb);

            init();

            byte* pathPtr = (byte*)Marshal.StringToCoTaskMemUTF8(hepPath);
            try
            {
                var gi = new GameInfo { Path = pathPtr };
                if (loadGame(&gi) != 1)
                    throw new InvalidOperationException($"Cycle {cycle}: retro_load_game returned 0");
            }
            finally
            {
                Marshal.FreeCoTaskMem((nint)pathPtr);
            }

            if (State.Quirks != 0x7UL)
                throw new InvalidOperationException($"Cycle {cycle}: Expected quirks 0x7, got 0x{State.Quirks:X}");
            if (State.OptionsCount != 15 || State.InputDescCount != 17)
                throw new InvalidOperationException($"Cycle {cycle}: Expected opts=15 descs=17, got opts={State.OptionsCount} descs={State.InputDescCount}");

            AvInfo av = default;
            getAvInfo(&av);
            if (av.BaseW == 0 || av.BaseH == 0 || Math.Abs(av.Fps - 60.0) > 0.01 || Math.Abs(av.SampleRate - 48000.0) > 0.01)
                throw new InvalidOperationException($"Bad AVInfo: {av.BaseW}x{av.BaseH} {av.Fps}fps {av.SampleRate}Hz");

            run();
            if (State.RealFrames < 1 || State.NonBlackPixels == 0)
                throw new InvalidOperationException($"Cycle {cycle}: Expected non-black frame, got real={State.RealFrames}, nonBlack={State.NonBlackPixels}");
            ulong hashInitial = State.LastFrameHash;

            run();
            if (State.DupeFrames < 1)
                throw new InvalidOperationException($"Cycle {cycle}: Expected CAN_DUPE idle frame");

            nuint sz = serSize();
            if (sz == 0)
                throw new InvalidOperationException($"Cycle {cycle}: retro_serialize_size returned 0");
            byte[] stateBuf = new byte[(int)sz];
            fixed (byte* p = stateBuf)
            {
                if (ser(p, sz) != 1)
                    throw new InvalidOperationException($"Cycle {cycle}: retro_serialize failed");
            }
            if (stateBuf[0] != (byte)'H' || stateBuf[1] != (byte)'S' || stateBuf[2] != (byte)'S' || stateBuf[3] != (byte)'1')
                throw new InvalidOperationException($"Cycle {cycle}: Missing HSS1 magic");

            // D-pad Down -> focus button [0]
            State.JoyBits = 1u << 5;
            run();
            State.JoyBits = 0;
            run();
            ulong hashFocused = State.LastFrameHash;
            if (hashFocused == hashInitial)
                throw new InvalidOperationException($"Cycle {cycle}: D-pad focus did not update framebuffer");

            // A -> confirm button [0]
            State.JoyBits = 1u << 8;
            run();
            State.JoyBits = 0;
            run();
            ulong hashClicked = State.LastFrameHash;
            if (hashClicked == hashFocused)
                throw new InvalidOperationException($"Cycle {cycle}: A confirm did not update framebuffer");

            // Select -> open OSK overlay
            State.JoyBits = 1u << 2;
            run();
            State.JoyBits = 0;
            run();
            ulong hashOsk = State.LastFrameHash;
            if (hashOsk == hashClicked)
                throw new InvalidOperationException($"Cycle {cycle}: Select OSK toggle did not update framebuffer");

            // Unserialize back to initial screen
            fixed (byte* p = stateBuf)
            {
                if (unser(p, sz) != 1)
                    throw new InvalidOperationException($"Cycle {cycle}: retro_unserialize failed");
            }
            run();

            if (State.AudioFrames != 9 * 800)
                throw new InvalidOperationException($"Cycle {cycle}: Expected 7200 audio frames, got {State.AudioFrames}");

            foreach (int rejectedCtx in new[] { 1, 2, 3, 4 })
            {
                State.SavestateContext = rejectedCtx;
                if (serSize() != 0)
                    throw new InvalidOperationException($"Cycle {cycle}: Expected serialize_size=0 in context {rejectedCtx}");
            }
            State.SavestateContext = 0;

            Console.WriteLine(
                $"CYCLE {cycle} PASS: {name} v{ver} | exports={RequiredExports.Length} | {av.BaseW}x{av.BaseH} | " +
                $"nonBlack={State.NonBlackPixels} | dupes={State.DupeFrames} | hss={sz}B | audio={State.AudioFrames} | " +
                $"quirks=0x{State.Quirks:X} | opts={State.OptionsCount} | descs={State.InputDescCount}");

            unloadGame();
            deinit();
        }
        finally
        {
            NativeLibrary.Free(lib);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SysInfo { public byte* Name, Version, Exts; public byte NeedFullpath, BlockExtract; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GameInfo { public byte* Path; public void* Data; public nuint Size; public byte* Meta; }

    [StructLayout(LayoutKind.Sequential)]
    private struct AvInfo { public uint BaseW, BaseH, MaxW, MaxH; public float Aspect; public double Fps, SampleRate; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RetroVar { public byte* Key, Val; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RetroDesc { public uint Port, Dev, Idx, Id; public byte* Desc; }

    private static class State
    {
        public static byte* SaveDirPtr;
        public static byte* SysDirPtr;
        public static uint JoyBits;
        public static int RealFrames;
        public static int DupeFrames;
        public static int NonBlackPixels;
        public static ulong LastFrameHash;
        public static long AudioFrames;
        public static ulong Quirks;
        public static int OptionsCount;
        public static int InputDescCount;
        public static int SavestateContext;

        public static void Reset()
        {
            JoyBits = 0;
            RealFrames = 0;
            DupeFrames = 0;
            NonBlackPixels = 0;
            LastFrameHash = 0;
            AudioFrames = 0;
            Quirks = 0;
            OptionsCount = 0;
            InputDescCount = 0;
            SavestateContext = 0;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static byte EnvCb(uint cmd, void* data)
        {
            switch (cmd)
            {
                case 3: *(byte*)data = 1; return 1; // GET_CAN_DUPE
                case 9: *(byte**)data = SysDirPtr; return 1; // GET_SYSTEM_DIRECTORY
                case 10: return *(int*)data == 1 ? (byte)1 : (byte)0; // SET_PIXEL_FORMAT (XRGB8888)
                case 11:
                    var d = (RetroDesc*)data;
                    int dc = 0;
                    while (d[dc].Desc != null) dc++;
                    InputDescCount = dc;
                    return 1;
                case 12: return 1; // SET_KEYBOARD_CALLBACK
                case 15: return 0; // GET_VARIABLE
                case 16:
                    var v = (RetroVar*)data;
                    int vc = 0;
                    while (v[vc].Key != null) vc++;
                    OptionsCount = vc;
                    return 1;
                case 17: *(byte*)data = 0; return 1; // GET_VARIABLE_UPDATE
                case 18: return 1; // SET_SUPPORT_NO_GAME
                case 27: return 0; // GET_LOG_INTERFACE
                case 31: *(byte**)data = SaveDirPtr; return 1; // GET_SAVE_DIRECTORY
                case 35: return 1; // SET_CONTROLLER_INFO
                case 37: return 1; // SET_GEOMETRY
                case 44: Quirks = *(ulong*)data; return 1; // SET_SERIALIZATION_QUIRKS
                case 51 | 0x10000: return 1; // GET_INPUT_BITMASKS
                case 60: return 1; // SET_MESSAGE_EXT
                case 72 | 0x10000: *(int*)data = SavestateContext; return 1; // GET_SAVESTATE_CONTEXT
                default: return 0;
            }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static void VideoCb(void* data, uint w, uint h, nuint pitch)
        {
            if (data == null)
            {
                DupeFrames++;
                return;
            }

            RealFrames++;
            int nonBlack = 0;
            ulong hash = 14695981039346656037UL;
            byte* rows = (byte*)data;
            for (uint y = 0; y < h; y++)
            {
                uint* px = (uint*)(rows + y * pitch);
                for (uint x = 0; x < w; x++)
                {
                    uint c = px[x] & 0x00FFFFFFu;
                    if (c != 0) nonBlack++;
                    if (((x + y) & 7) == 0)
                    {
                        hash ^= c;
                        hash *= 1099511628211UL;
                    }
                }
            }

            NonBlackPixels = nonBlack;
            LastFrameHash = hash;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static void AudioSampleCb(short l, short r) => AudioFrames++;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static nuint AudioBatchCb(short* data, nuint frames)
        {
            AudioFrames += (long)frames;
            return frames;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static void InputPollCb() { }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static short InputStateCb(uint port, uint dev, uint idx, uint id)
        {
            if (port == 0 && dev == 1 && id == 256)
                return unchecked((short)(ushort)JoyBits);
            return 0;
        }
    }
}
'@
    [System.IO.File]::WriteAllText((Join-Path $smokeProjDir "Program.cs"), $programCs, $utf8NoBom)

    $stagedDll = Join-Path $coresDir $requiredCore
    & dotnet run --project (Join-Path $smokeProjDir "AbiSmoke.csproj") -c Release -- $stagedDll $hepPath $saveDir $sysDir $ExpectedVersion
    if ($LASTEXITCODE -ne 0) {
        throw "Libretro C ABI smoke test failed with exit code $LASTEXITCODE."
    }

    Write-Host "Staged RetroArch tree at: $stageFull"
    Get-ChildItem -LiteralPath $stageFull -Recurse -File |
        Select-Object @{ Name = "Path"; Expression = { [System.IO.Path]::GetRelativePath($stageFull, $_.FullName) } }, Length |
        Format-Table -AutoSize
}
finally {
    if (Test-Path -LiteralPath $workRoot) {
        Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
