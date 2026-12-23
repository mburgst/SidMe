using System.Runtime.InteropServices;

namespace SidMe.Gui;

/// <summary>
/// Keeps Avalonia's own HarfBuzz apart from the system's. FreeType 2.14 opens
/// libharfbuzz.so.0 with RTLD_GLOBAL when fontconfig scans fonts, on a first start
/// or after a font was installed. .NET binds libHarfBuzzSharp lazily, so its calls
/// to itself then went to the system's library, another version with another memory
/// layout, and the program died with "free(): invalid pointer" on its first text.
/// </summary>
internal static partial class LinuxFonts
{
    private const string HarfBuzz = "libHarfBuzzSharp.so";
    private const int RtldNow = 2;

    /// <summary>
    /// Loads the bundled library before anything touches a font, with every symbol
    /// bound at once and so to itself. Best effort: without it the lazy load remains.
    /// </summary>
    public static void BindHarfBuzz()
    {
        if (!OperatingSystem.IsLinux())
            return;

        string directories = AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string ?? string.Empty;
        string? library = directories.Split(':', StringSplitOptions.RemoveEmptyEntries).Append(AppContext.BaseDirectory)
            .Select(directory => Path.Combine(directory, HarfBuzz))
            .FirstOrDefault(File.Exists);
        if (library is null)
            return;

        try
        {
            _ = OpenFromLibc(library, RtldNow);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Before glibc 2.34 dlopen was in libdl.
            try
            {
                _ = OpenFromLibdl(library, RtldNow);
            }
            catch (Exception inner) when (inner is DllNotFoundException or EntryPointNotFoundException)
            {
            }
        }
    }

    [LibraryImport("libc.so.6", EntryPoint = "dlopen", StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr OpenFromLibc(string path, int flags);

    [LibraryImport("libdl.so.2", EntryPoint = "dlopen", StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr OpenFromLibdl(string path, int flags);
}
