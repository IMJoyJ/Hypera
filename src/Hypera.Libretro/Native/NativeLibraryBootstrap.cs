using System.Reflection;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Hypera.Libretro.Native;

/// <summary>
/// Bootstraps NativeAOT shared-library runtime safety when loaded inside RetroArch:
/// <list type="number">
/// <item>Pins the Windows module handle via <c>GET_MODULE_HANDLE_EX_FLAG_PIN</c> so RetroArch's
/// <c>FreeLibrary</c> during content close / core switching never unloads the NativeAOT runtime.</item>
/// <item>Installs <see cref="NativeLibrary.SetDllImportResolver"/> for companion native dependencies
/// (<c>libSkiaSharp</c>, <c>libHarfBuzzSharp</c>, <c>e_sqlite3</c>) searching
/// <c>&lt;coreDir&gt;/hypera/</c>, <c>&lt;coreDir&gt;/</c>, and <c>&lt;systemDir&gt;/hypera/</c>.</item>
/// </list>
/// </summary>
internal static class NativeLibraryBootstrap
{
    private const uint GetModuleHandleExFlagPin = 0x00000001;
    private const uint GetModuleHandleExFlagFromAddress = 0x00000004;

    private static int s_initialized;
    private static string? s_coreDirectory;
    private static volatile string? s_systemDirectory;

    public static string? CoreDirectory => s_coreDirectory;

    public static void SetSystemDirectory(string? systemDirectory)
    {
        if (!string.IsNullOrWhiteSpace(systemDirectory))
        {
            s_systemDirectory = systemDirectory.Trim();
        }
    }

    public static void EnsureInitialized(nint addressInsideModule)
    {
        if (Interlocked.Exchange(ref s_initialized, 1) != 0)
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            TryPinAndLocateWindowsModule(addressInsideModule);
        }

        TryRegisterResolver(typeof(SKImageInfo).Assembly);
        TryRegisterResolver(typeof(HarfBuzzSharp.Blob).Assembly);
        TryRegisterResolver(typeof(SQLitePCL.raw).Assembly);
        TryRegisterResolver(typeof(SQLitePCL.SQLite3Provider_e_sqlite3).Assembly);
        TryRegisterResolver(typeof(NativeLibraryBootstrap).Assembly);
    }

    private static void TryRegisterResolver(Assembly assembly)
    {
        try
        {
            NativeLibrary.SetDllImportResolver(assembly, ResolveCompanionLibrary);
        }
        catch (InvalidOperationException)
        {
            // A resolver was already registered on this assembly (e.g., in managed test host).
        }
    }

    private static nint ResolveCompanionLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (string.IsNullOrWhiteSpace(libraryName))
        {
            return nint.Zero;
        }

        string fileName = NormalizeNativeFileName(libraryName);

        if (!string.IsNullOrEmpty(s_coreDirectory))
        {
            if (TryLoadPath(Path.Combine(s_coreDirectory, "hypera", fileName), out nint subHandle))
            {
                return subHandle;
            }

            if (TryLoadPath(Path.Combine(s_coreDirectory, fileName), out nint flatHandle))
            {
                return flatHandle;
            }
        }

        string? sysDir = s_systemDirectory;
        if (!string.IsNullOrEmpty(sysDir))
        {
            if (TryLoadPath(Path.Combine(sysDir, "hypera", fileName), out nint sysHandle))
            {
                return sysHandle;
            }
        }

        return NativeLibrary.TryLoad(libraryName, assembly, searchPath, out nint defaultHandle)
            ? defaultHandle
            : nint.Zero;
    }

    private static bool TryLoadPath(string candidatePath, out nint handle)
    {
        handle = nint.Zero;
        return File.Exists(candidatePath) && NativeLibrary.TryLoad(candidatePath, out handle);
    }

    private static string NormalizeNativeFileName(string libraryName)
    {
        if (OperatingSystem.IsWindows())
        {
            return libraryName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? libraryName
                : libraryName + ".dll";
        }

        if (OperatingSystem.IsMacOS())
        {
            string name = libraryName.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase)
                ? libraryName
                : libraryName + ".dylib";
            return name.StartsWith("lib", StringComparison.Ordinal) ? name : "lib" + name;
        }

        string soName = libraryName.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ||
                        libraryName.Contains(".so.", StringComparison.OrdinalIgnoreCase)
            ? libraryName
            : libraryName + ".so";
        return soName.StartsWith("lib", StringComparison.Ordinal) ? soName : "lib" + soName;
    }

    private static unsafe void TryPinAndLocateWindowsModule(nint addressInsideModule)
    {
        if (addressInsideModule == nint.Zero)
        {
            return;
        }

        if (!GetModuleHandleExW(GetModuleHandleExFlagFromAddress | GetModuleHandleExFlagPin, addressInsideModule, out nint hModule) ||
            hModule == nint.Zero)
        {
            return;
        }

        char[] buffer = new char[1024];
        fixed (char* ptr = buffer)
        {
            uint len = GetModuleFileNameW(hModule, ptr, (uint)buffer.Length);
            if (len > 0 && len < buffer.Length)
            {
                string modulePath = new(buffer, 0, (int)len);
                s_coreDirectory = Path.GetDirectoryName(modulePath);
            }
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetModuleHandleExW(uint dwFlags, nint lpModuleName, out nint phModule);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern unsafe uint GetModuleFileNameW(nint hModule, char* lpFilename, uint nSize);
}
