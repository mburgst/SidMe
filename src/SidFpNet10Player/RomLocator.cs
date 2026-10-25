using SidFpNet10Player.Model;

namespace SidFpNet10Player;

public static class RomLocator
{
    private const int KernalSize = 8192;
    private const int BasicSize = 8192;
    private const int ChargenSize = 4096;

    // In priority order. Matched without regard to case, so these need no
    // upper-case duplicates, and a "Kernal.bin" is found on Linux too: the old
    // list probed exact spellings only, and missed every mixed-case name there.
    private static readonly string[] KernalNames =
    [
        "kernal-901227-03.bin",
        "kernal-901227-02.bin",
        "kernal-901227-01.bin",
        "kernal-251104-04.bin",
        "kernal-390852-01.bin",
        "kernal-901246-01.bin",
        "kernal-906145-02.bin",
        "kernal.bin",
        "kernal.rom",
        "kernal",
    ];

    private static readonly string[] BasicNames =
    [
        "basic-901226-01.bin",
        "basic.bin",
        "basic.rom",
        "basic",
    ];

    private static readonly string[] ChargenNames =
    [
        "chargen-901225-01.bin",
        "chargen-906143-02.bin",
        "chargen.bin",
        "chargen.rom",
        "chargen",
        "characters.bin",
        "characters.rom",
        "characters",
    ];

    /// <summary>The roms folder beside the executable, and only that folder.</summary>
    public static string RomDirectory => Path.Combine(AppContext.BaseDirectory, "roms");

    /// <summary>
    /// Deliberately restricted: ROMs are only loaded from the app's own roms
    /// folder. No probing of VICE/MSYS2/system paths and no recursive scan.
    /// </summary>
    public static RomSet Locate() => Locate(RomDirectory);

    /// <summary>The same lookup in another folder, for the checks.</summary>
    internal static RomSet Locate(string directory)
    {
        // One listing, looked up by name, instead of a probe per candidate per
        // spelling: up to 31 stat calls on every R key press. Every case variant is
        // kept: on a case-sensitive file system "kernal.bin" and "KERNAL.BIN" are
        // two files, and dropping one could hide the good copy behind a bad one.
        Dictionary<string, List<string>> files = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string file in Directory.EnumerateFiles(directory))
            {
                string name = Path.GetFileName(file);
                if (!files.TryGetValue(name, out List<string>? variants))
                    files[name] = variants = new List<string>();
                variants.Add(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No folder, or an unreadable one: no ROMs.
        }

        return new RomSet(
            ReadFirst(files, KernalNames, KernalSize),
            ReadFirst(files, BasicNames, BasicSize),
            ReadFirst(files, ChargenNames, ChargenSize),
            directory);
    }

    /// <summary>
    /// The first candidate that exists with exactly the expected size. The bridge
    /// would ignore any other size anyway: libsidplayfp copies a fixed length from
    /// each ROM pointer, so a short buffer would be a heap over-read.
    /// </summary>
    private static byte[]? ReadFirst(Dictionary<string, List<string>> files, string[] names, int expectedSize)
    {
        foreach (string name in names)
        {
            if (!files.TryGetValue(name, out List<string>? variants))
                continue;

            // The spelling the list asks for first, then any other case variants in
            // ordinal order, so the choice never depends on directory order.
            IEnumerable<string> ordered = variants
                .OrderBy(path => string.Equals(Path.GetFileName(path), name, StringComparison.Ordinal) ? 0 : 1)
                .ThenBy(path => Path.GetFileName(path), StringComparer.Ordinal);

            foreach (string path in ordered)
            {
                try
                {
                    if (new FileInfo(path).Length == expectedSize)
                        return File.ReadAllBytes(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Unreadable: try the next variant, then the next name.
                }
            }
        }

        return null;
    }
}
