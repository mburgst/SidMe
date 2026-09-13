namespace SidFpNet10Player.Model;

public sealed record AudioDebugInfo(
    ulong CallbackCount,
    ulong RenderChunkCount,
    int LastPlayFrames,
    int LastMixedSamples,
    int LastBufferBytes,
    int LastDeviceStartResult,
    int Playing,
    uint InstalledSids,
    uint QueueSamples,
    uint Underruns,
    string LastError)
{
    public static AudioDebugInfo Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, string.Empty);

    public string ToShortString() =>
        $"cb={CallbackCount}, chunks={RenderChunkCount}, play={LastPlayFrames}, mix={LastMixedSamples}, buf={LastBufferBytes}, sids={InstalledSids}, buffered={QueueSamples}, underruns={Underruns}, ma={LastDeviceStartResult}";
}
