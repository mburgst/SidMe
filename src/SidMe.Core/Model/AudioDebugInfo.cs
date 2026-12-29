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
    /// <summary>Device blocks waiting for PCM after a seek or resumed voice change.</summary>
    public uint PcmWaits { get; init; }
    /// <summary>Other short PCM blocks while the render is still running.</summary>
    public uint PcmUnderruns { get; init; }
    /// <summary>Playback stops at the end of a complete or partial cache.</summary>
    public uint PcmEnds { get; init; }

    public static AudioDebugInfo Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, string.Empty, 0, 0);

    public string ToShortString() =>
        $"cb={CallbackCount}, chunks={RenderChunkCount}, play={LastPlayFrames}, mix={LastMixedSamples}, buf={LastBufferBytes}, sids={InstalledSids}, buffered={QueueSamples}, underruns={Underruns}, peak={OutputPeak}, ma={LastDeviceStartResult}"
        + (PcmWaits != 0 || PcmUnderruns != 0 || PcmEnds != 0
            ? $", PCM waits={PcmWaits}, underruns={PcmUnderruns}, ends={PcmEnds}" : string.Empty)
        + (DeviceRestarts > 0 ? $", device reopened={DeviceRestarts}" : string.Empty);
}
