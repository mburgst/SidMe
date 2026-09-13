using System.Reflection;
using System.Runtime.InteropServices;

namespace SidFpNet10Player.Interop;

internal static unsafe class SidFpNative
{
    private const string LibraryName = "sidfpbridge";

    static SidFpNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(SidFpNative).Assembly, ResolveNativeLibrary);
    }

    private static IntPtr ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName != LibraryName)
            return IntPtr.Zero;

        foreach (string candidate in NativeLibraryCandidates())
        {
            if (!File.Exists(candidate))
                continue;

            PreloadBridgeDependencies(Path.GetDirectoryName(candidate));

            if (NativeLibrary.TryLoad(candidate, out IntPtr handle))
                return handle;
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// Loads libsidplayfp and libresidfp out of the same folder as the bridge before
    /// the bridge itself, so the platform loader never has to search for them.
    /// </summary>
    /// <remarks>
    /// The bootstrap scripts configure both libraries with an absolute prefix and
    /// libtool bakes that path in, mangling any <c>$ORIGIN</c> rpath passed through
    /// configure. A copied package therefore resolved its libraries only on the
    /// machine that built it. Preloading sidesteps that: on Linux the loader matches
    /// a pending dependency by SONAME against what is already mapped, and dyld
    /// matches by install name, so the sibling copies satisfy the bridge's
    /// dependencies whatever paths were recorded at link time.
    /// Order matters, because libsidplayfp itself needs libresidfp.
    /// </remarks>
    private static void PreloadBridgeDependencies(string? directory)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return;

        foreach (string stem in DependencyStems)
        {
            foreach (string candidate in SharedLibraryCandidates(directory, stem))
            {
                // Best effort by design: on Windows the loader already searches the
                // bridge's own directory, and a statically linked build has no
                // sibling to find.
                if (NativeLibrary.TryLoad(candidate, out _))
                    break;
            }
        }
    }

    private static readonly string[] DependencyStems = ["libresidfp", "libsidplayfp"];

    /// <summary>
    /// Shared libraries in <paramref name="directory"/> whose name starts with
    /// <paramref name="stem"/>, most specific first. Version numbers are matched
    /// rather than hard-coded so a library soname bump needs no code change.
    /// </summary>
    private static IEnumerable<string> SharedLibraryCandidates(string directory, string stem)
    {
        string[] extensions = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? [".dll"]
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? [".dylib"]
            : [".so"];

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(directory, stem + "*");
        }
        catch (IOException)
        {
            yield break;
        }
        catch (UnauthorizedAccessException)
        {
            yield break;
        }

        // "libsidplayfp.so.7" before "libsidplayfp.so": the versioned file is the
        // real object, the bare name is usually a development symlink.
        foreach (string file in files
                     .Where(f => extensions.Any(e => f.Contains(e, StringComparison.OrdinalIgnoreCase)))
                     .OrderByDescending(f => f.Length))
        {
            yield return file;
        }
    }

    private static IEnumerable<string> NativeLibraryCandidates()
    {
        string fileName = NativeLibraryFileName();
        string rid = RuntimeIdentifier();
        string baseDir = AppContext.BaseDirectory;

        yield return Path.Combine(baseDir, fileName);
        yield return Path.Combine(baseDir, "native", fileName);
        yield return Path.Combine(baseDir, "runtimes", rid, "native", fileName);
        yield return Path.Combine(Environment.CurrentDirectory, fileName);
        yield return Path.Combine(Environment.CurrentDirectory, "native", fileName);
    }

    private static string NativeLibraryFileName()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return "sidfpbridge.dll";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return "libsidfpbridge.dylib";
        return "libsidfpbridge.so";
    }

    private static string RuntimeIdentifier()
    {
        string os = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win" :
                    RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx" : "linux";

        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
        };

        return $"{os}-{arch}";
    }

    /// <summary>Must match SIDFP_ABI_VERSION in sidfp_bridge.h.</summary>
    internal const int ExpectedAbiVersion = 5;

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_abi_version();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_settings_size();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_tune_info_size();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_debug_info_size();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_cache_info_size();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_has_residfp31_tunables();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sidfp_last_create_error();

    /// <summary>Why the most recent sidfp_create returned null, or an empty string.</summary>
    internal static string GetLastCreateError()
    {
        IntPtr ptr = sidfp_last_create_error();
        return ptr == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUTF8(ptr) ?? string.Empty;
    }

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr sidfp_create(
        int sampleRate,
        int stereo,
        byte[]? kernalRom,
        int kernalLength,
        byte[]? basicRom,
        int basicLength,
        byte[]? chargenRom,
        int chargenLength);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void sidfp_destroy(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_load_memory(
        IntPtr handle,
        byte[] sidData,
        int sidDataLength,
        int subtune);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_get_tune_info(IntPtr handle, out NativeTuneInfo info);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_play(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_pause(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_stop(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_set_subtune(IntPtr handle, int subtune);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_is_playing(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint sidfp_time_ms(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void sidfp_set_volume(IntPtr handle, float volume);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_get_debug_info(IntPtr handle, out NativeDebugInfo info);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_get_settings(IntPtr handle, out NativeSidSettings settings);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_set_settings(IntPtr handle, ref NativeSidSettings settings);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_cache_start(
        IntPtr handle,
        uint targetMs,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? wavPath);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_cache_cancel(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_cache_get_info(IntPtr handle, out NativeCacheInfo info);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_cache_seek_ms(IntPtr handle, uint positionMs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sidfp_cache_set_playback(IntPtr handle, int enabled);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sidfp_last_error(IntPtr handle);

    internal static string GetLastError(IntPtr handle)
    {
        IntPtr ptr = sidfp_last_error(handle);
        return ptr == IntPtr.Zero
            ? "Unknown native libsidplayfp/miniaudio error."
            : Marshal.PtrToStringUTF8(ptr) ?? "Unknown native libsidplayfp/miniaudio error.";
    }
}
