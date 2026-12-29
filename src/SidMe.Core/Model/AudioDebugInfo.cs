namespace SidMe.Model;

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
    string LastError,
    int OutputPeak,
    uint DeviceRestarts)
{
    /// <summary>
    /// Filled by callers that want the playback clock sampled alongside the rest,
    /// so the two cannot drift apart between reads. Not part of the native struct.
    /// </summary>
    public TimeSpan CurrentTimeAtSample { get; init; }

    /// <summary>Longest interval between active device callbacks, in microseconds.</summary>
    public uint MaxCallbackGapUs { get; init; }
    /// <summary>Longest live chunk render including the filter wait, in microseconds.</summary>
    public uint MaxLiveRenderUs { get; init; }

    public static AudioDebugInfo Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, string.Empty, 0, 0);

    public string ToShortString() =>
        $"cb={CallbackCount}, chunks={RenderChunkCount}, play={LastPlayFrames}, mix={LastMixedSamples}, buf={LastBufferBytes}, sids={InstalledSids}, buffered={QueueSamples}, underruns={Underruns}, peak={OutputPeak}, ma={LastDeviceStartResult}"
        + (DeviceRestarts > 0 ? $", device reopened={DeviceRestarts}" : string.Empty);
}
