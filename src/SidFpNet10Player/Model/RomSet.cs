namespace SidFpNet10Player.Model;

public sealed record RomSet(byte[]? Kernal, byte[]? Basic, byte[]? Chargen, string SourceDirectory)
{
    public bool HasKernal => Kernal is { Length: > 0 };
    public bool HasBasic => Basic is { Length: > 0 };
    public bool HasChargen => Chargen is { Length: > 0 };

    public string Summary => $"KERNAL={(HasKernal ? "yes" : "no")}, BASIC={(HasBasic ? "yes" : "no")}, CHARGEN={(HasChargen ? "yes" : "no")}";
}
