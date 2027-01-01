using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Every native call in this assembly goes through the LibraryImport stubs below,
// which the source generator writes out at compile time. Turning runtime
// marshalling off makes that a guarantee: nothing can fall back to the runtime's
// reflection-based marshaller, and every struct crossing the boundary has to stay
// blittable. For anyone adding interop here later: a plain [DllImport] or a
// marshalled delegate in this assembly gets no bool or string marshalling at all.
[assembly: DisableRuntimeMarshalling]

namespace SidMe.Interop;

internal static partial class SidFpNative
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
        // real object, the bare name is usually a development symlink. Between two
        // versions of the same length, newest first, compared number by number. Left
        // to enumeration order, a stale libresidfp.so.0.2.2 beside 0.2.3 won on a
        // file system that lists entries alphabetically.
        foreach (string file in files
                     .Where(f => extensions.Any(e => f.Contains(e, StringComparison.OrdinalIgnoreCase)))
                     .OrderByDescending(f => f.Length)
                     .ThenByDescending(Path.GetFileName, VersionedNameComparer.Instance))
        {
            yield return file;
        }
    }

    /// <summary>Orders file names segment by segment, numeric segments by value.</summary>
    private sealed class VersionedNameComparer : IComparer<string?>
    {
        public static readonly VersionedNameComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            string[] a = (x ?? string.Empty).Split('.');
            string[] b = (y ?? string.Empty).Split('.');
            for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
            {
                int order = int.TryParse(a[i], out int na) && int.TryParse(b[i], out int nb)
                    ? na.CompareTo(nb)
                    : string.CompareOrdinal(a[i], b[i]);
                if (order != 0)
                    return order;
            }
            return a.Length.CompareTo(b.Length);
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
    internal const int ExpectedAbiVersion = 18;

    // Every export is cdecl. Only sidfp_cache_start takes a string, marshalled as
    // UTF-8. The two const char* returns stay IntPtr on purpose: a string return
    // would make the generated stub free the buffer with Marshal.FreeCoTaskMem, and
    // those buffers belong to the bridge.

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_abi_version();

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_settings_size();

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_tune_info_size();

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_debug_info_size();

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_cache_info_size();

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_compare_info_size();

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial IntPtr sidfp_last_create_error();

    /// <summary>Why the most recent sidfp_create returned null, or an empty string.</summary>
    internal static string GetLastCreateError()
    {
        IntPtr ptr = sidfp_last_create_error();
        return ptr == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUTF8(ptr) ?? string.Empty;
    }

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial SidFpHandle sidfp_create(
        int sampleRate,
        int stereo,
        byte[]? kernalRom,
        int kernalLength,
        byte[]? basicRom,
        int basicLength,
        byte[]? chargenRom,
        int chargenLength);

    /// <summary>Only <see cref="SidFpHandle.ReleaseHandle"/> calls this.</summary>
    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void sidfp_destroy(IntPtr handle);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_load_memory(SidFpHandle handle, byte[] sidData, int sidDataLength, int subtune);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_get_tune_info(SidFpHandle handle, out NativeTuneInfo info);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_get_chip_info(SidFpHandle handle, uint chip, out ushort address, out int requested, out int effective);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_play(SidFpHandle handle);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_pause(SidFpHandle handle);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_stop(SidFpHandle handle);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_set_subtune(SidFpHandle handle, int subtune);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_is_playing(SidFpHandle handle);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial uint sidfp_time_ms(SidFpHandle handle);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void sidfp_set_volume(SidFpHandle handle, float volume);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_get_debug_info(SidFpHandle handle, out NativeDebugInfo info);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_get_settings(SidFpHandle handle, out NativeSidSettings settings);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_set_settings(SidFpHandle handle, in NativeSidSettings settings);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_cache_start(SidFpHandle handle, uint targetMs, string? wavPath);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_cache_cancel(SidFpHandle handle);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_cache_get_info(SidFpHandle handle, out NativeCacheInfo info);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_cache_get_last_export(SidFpHandle handle, out NativeCacheInfo info);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_cache_seek_ms(SidFpHandle handle, uint positionMs);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_cache_set_playback(SidFpHandle handle, int enabled);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_cache_take_over(SidFpHandle handle);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_compare_start(SidFpHandle handle, in NativeSidSettings other, uint targetMs);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_compare_select(SidFpHandle handle, int other);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_compare_end(SidFpHandle handle);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_compare_get_info(SidFpHandle handle, out NativeCompareInfo info);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_set_muted_voices(SidFpHandle handle, uint mask);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sidfp_set_muted_voices64(SidFpHandle handle, ulong mask);

    /// <summary>Needs no player, so this may be the first call into the library.</summary>
    internal static unsafe int Unpack7z(string archivePath, delegate* unmanaged[Cdecl]<IntPtr, ushort*, int, byte*, ulong, int> callback, IntPtr context) =>
        sidfp_unpack_7z(archivePath, callback, context);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe partial int sidfp_unpack_7z(string archivePath, delegate* unmanaged[Cdecl]<IntPtr, ushort*, int, byte*, ulong, int> callback, IntPtr context);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial IntPtr sidfp_last_error(SidFpHandle handle);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial IntPtr sidfp_audio_backend(SidFpHandle handle);

    /// <summary>miniaudio's name for the output backend, "Null" when playback is silent.</summary>
    internal static string GetAudioBackend(SidFpHandle handle)
    {
        // A static string in the bridge, so there is no lifetime to guard.
        IntPtr ptr = sidfp_audio_backend(handle);
        return ptr == IntPtr.Zero ? "none" : Marshal.PtrToStringUTF8(ptr) ?? "none";
    }

    internal static string GetLastError(SidFpHandle handle)
    {
        // The returned pointer is into the player. Hold a reference until the text
        // is copied: the stub's own reference ends when the call returns, and a
        // Dispose on another thread could destroy the player in between.
        bool added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            IntPtr ptr = sidfp_last_error(handle);
            return ptr == IntPtr.Zero
                ? "Unknown native libsidplayfp/miniaudio error."
                : Marshal.PtrToStringUTF8(ptr) ?? "Unknown native libsidplayfp/miniaudio error.";
        }
        finally
        {
            if (added)
                handle.DangerousRelease();
        }
    }
}
