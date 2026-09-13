using SidFpNet10Player.Model;

namespace SidFpNet10Player;

public static class RomLocator
{
    private static readonly RomCandidate[] KernalCandidates =
    [
        new("kernal-901227-03.bin", 8192),
        new("kernal-901227-02.bin", 8192),
        new("kernal-901227-01.bin", 8192),
        new("kernal-251104-04.bin", 8192),
        new("kernal-390852-01.bin", 8192),
        new("kernal-901246-01.bin", 8192),
        new("kernal-906145-02.bin", 8192),
        new("kernal.bin", 8192),
        new("kernal.rom", 8192),
        new("kernal", 8192),
        new("KERNAL.BIN", 8192),
        new("KERNAL.ROM", 8192),
        new("KERNAL", 8192),
    ];

    private static readonly RomCandidate[] BasicCandidates =
    [
        new("basic-901226-01.bin", 8192),
        new("basic.bin", 8192),
        new("basic.rom", 8192),
        new("basic", 8192),
        new("BASIC.BIN", 8192),
        new("BASIC.ROM", 8192),
        new("BASIC", 8192),
    ];

    private static readonly RomCandidate[] ChargenCandidates =
    [
        new("chargen-901225-01.bin", 4096),
        new("chargen-906143-02.bin", 4096),
        new("chargen.bin", 4096),
        new("chargen.rom", 4096),
        new("chargen", 4096),
        new("characters.bin", 4096),
        new("characters.rom", 4096),
        new("characters", 4096),
        new("CHARGEN.BIN", 4096),
        new("CHARGEN.ROM", 4096),
        new("CHARGEN", 4096),
    ];

    public static RomSet Locate(string? explicitDirectory = null)
    {
        // Deliberately restricted: ROMs are only loaded from the app's local
        // output "roms" directory, or from an explicitly supplied directory.
        // No probing of VICE/MSYS2/system paths and no recursive fallback scan.
        string directory = !string.IsNullOrWhiteSpace(explicitDirectory)
            ? explicitDirectory
            : Path.Combine(AppContext.BaseDirectory, "roms");

        if (!Directory.Exists(directory))
            return new RomSet(null, null, null, Path.Combine(AppContext.BaseDirectory, "roms"));

        byte[]? kernal = ReadFirstExisting(directory, KernalCandidates);
        byte[]? basic = ReadFirstExisting(directory, BasicCandidates);
        byte[]? chargen = ReadFirstExisting(directory, ChargenCandidates);

        if (kernal is null && basic is null && chargen is null)
            return new RomSet(null, null, null, directory);

        return new RomSet(kernal, basic, chargen, directory);
    }

    private static byte[]? ReadFirstExisting(string directory, IReadOnlyList<RomCandidate> candidates)
    {
        foreach (RomCandidate candidate in candidates)
        {
            string path = Path.Combine(directory, candidate.FileName);
            byte[]? rom = ReadIfExpectedSize(path, candidate.ExpectedSize);
            if (rom is not null)
                return rom;
        }

        return null;
    }

    private static byte[]? ReadIfExpectedSize(string path, int expectedSize)
    {
        try
        {
            FileInfo info = new(path);
            if (!info.Exists || info.Length != expectedSize)
                return null;

            return File.ReadAllBytes(path);
        }
        catch
        {
            return null;
        }
    }

    private readonly record struct RomCandidate(string FileName, int ExpectedSize);
}
