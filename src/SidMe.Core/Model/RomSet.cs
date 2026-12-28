namespace SidMe.Model;

public sealed record RomSet(byte[]? Kernal, byte[]? Basic, byte[]? Chargen, string SourceDirectory)
{
    public bool HasKernal => Kernal is { Length: > 0 };
    public bool HasBasic => Basic is { Length: > 0 };
    public bool HasChargen => Chargen is { Length: > 0 };

    internal bool SameContents(RomSet other) =>
        Kernal.AsSpan().SequenceEqual(other.Kernal) && Basic.AsSpan().SequenceEqual(other.Basic)
        && Chargen.AsSpan().SequenceEqual(other.Chargen);

    public string Summary => $"KERNAL={(HasKernal ? "yes" : "no")}, BASIC={(HasBasic ? "yes" : "no")}, CHARGEN={(HasChargen ? "yes" : "no")}";
}
