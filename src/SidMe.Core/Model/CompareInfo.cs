namespace SidMe.Model;

/// <summary>A comparison of the player's settings, A, with other ones, B.</summary>
/// <param name="Active">B was started for the tune as it is loaded.</param>
/// <param name="Rendered">How far B has been rendered.</param>
/// <param name="DifferenceDb">How much louder B is before the two are matched, null while that is not known.</param>
public sealed record CompareInfo(
    bool Active,
    bool HeardOther,
    bool Rendering,
    bool Complete,
    TimeSpan Rendered,
    int LastResult,
    float? DifferenceDb,
    string LastError);
