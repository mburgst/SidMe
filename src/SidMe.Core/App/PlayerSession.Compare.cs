using SidMe.Config;
using SidMe.Model;

namespace SidMe.App;

/// <summary>The A/B comparison: the tune with the player's settings, A, and with other ones, B, at the same position.</summary>
internal sealed partial class PlayerSession
{
    /// <summary>What B is rendered with. Holds only while the bridge says a comparison is active.</summary>
    private SidPlaybackSettings? _compared;
    private ushort _addressAtComparison;
    private string _difference = string.Empty;
    private (string A, string Pending, string B) _compareNotes;

    /// <summary>The side to be heard, true for B, as soon as its render has reached the position; <see cref="Poll"/> sees to it.</summary>
    private bool? _compareTarget;
    private bool _endAfterSwitch;
    private SidPlaybackSettings? _replaceAfterSwitch;

    /// <summary>B has been asked for and is not ready to be heard.</summary>
    public bool IsComparePending => _compareTarget == true;
    public bool IsReturnPending => _compareTarget == false;

    private void CancelPendingSwitch()
    {
        _replaceAfterSwitch = null;
        _endAfterSwitch = false;
        _compareTarget = null;
    }

    /// <summary>The other settings while a comparison is on, null otherwise.</summary>
    public SidPlaybackSettings? Compared => _compared is not null && HasTune && Player.CompareInfo.Active ? _compared : null;

    /// <summary>What the player's state shows of a comparison, null without one.</summary>
    public string? CompareNote => ComparisonStatus().Note;

    public (string? Note, bool HeardOther) ComparisonStatus()
    {
        if (_compared is null || !HasTune || Player.ComparisonSides is not { Active: true } info)
            return (null, false);
        string note = info.HeardOther ? _compareNotes.B : IsComparePending ? _compareNotes.Pending : _compareNotes.A;
        return (note, info.HeardOther);
    }

    /// <summary>E: starts a comparison, with the settings of the last one, or changes over between A and B.</summary>
    public string ToggleCompare()
    {
        if (Compared is null)
            return CompareWith(Config.Compared is SidPlaybackSettings last && IsDifferent(last) ? last : WithOtherChip());

        if (_compareTarget is bool waiting)
        {
            CancelPendingSwitch();
            return waiting ? "Staying with A, your settings. E goes to B." : "Staying with B. E goes to A.";
        }
        bool toA = Player.CompareInfo.HeardOther;
        if (toA)
            EnsureReturnRender();
        return SelectCompared(!toA);
    }

    /// <summary>Compares the player's settings with <paramref name="other"/>, which is heard as soon as it is ready.</summary>
    public string CompareWith(SidPlaybackSettings other)
    {
        if (!HasTune)
            return "Load a SID first.";
        other = SidPlaybackSettings.Normalize(other);
        SidPlaybackSettings current = PlaybackSettings;
        string difference = ConfigOptions.Difference(ForCurrentTune(current), ForCurrentTune(other));
        if (difference.Length == 0)
        {
            if (current.ThirdSidAddress != other.ThirdSidAddress)
                return "Nothing to compare. The tune already supplies that SID.";
            return current.EmulationEngine == 1 && current != other
                ? "Nothing to compare. SIDLite ignores the changed options."
                : "Nothing to compare: these are the settings in use.";
        }

        // The bridge drops B's samples when a draft replaces it. Switch
        // safely to A first, even if its render was previously cancelled.
        CancelPendingSwitch();
        EnsureReturnRender();
        if (Player.CompareInfo.HeardOther)
        {
            string message = SelectCompared(false);
            if (_compareTarget == false)
            {
                _replaceAfterSwitch = other;
                return "Waiting for A to reach this position before replacing B.";
            }
            if (Player.CompareInfo.HeardOther)
                return message;
            Player.EndCompare();
        }

        Player.StartCompare(other, CacheFiles.TargetLength(Hvsc, Player.CurrentInfo));
        _compared = other;
        _addressAtComparison = current.ThirdSidAddress;
        // A settings change ends the comparison. Between changes the labels
        // stay the same even while the cursor and the measured gain advance.
        _difference = difference;
        _compareNotes = ($"hearing A, your settings; B: {difference}",
            $"B is being rendered: {difference}", $"hearing B: {difference}");
        Config.Compared = other;
        Config.ComparedSelected = true;
        return WithSaveWarning(SelectCompared(other: true), TrySaveConfig());
    }

    /// <summary>Takes B's settings for the player's own, as if they had been set in the configuration.</summary>
    public string KeepCompared()
    {
        if (Compared is not SidPlaybackSettings other)
            return "There is no comparison running; E starts one.";

        // A SIDLite comparison cannot audition ReSIDfp-only options. In
        // particular keep edits made to them while B was rendering or playing.
        if (other.EmulationEngine == 1 && _deferredSettings is { EmulationEngine: 1 } pending)
            other = other with
            {
                DigiBoost = pending.DigiBoost, SamplingMethod = pending.SamplingMethod,
                Filter6581Curve = pending.Filter6581Curve, Filter6581Range = pending.Filter6581Range,
                Filter8580Curve = pending.Filter8580Curve, Caps6581 = pending.Caps6581,
                CombinedWaveformsStrength = pending.CombinedWaveformsStrength, StrongPulseSaw = pending.StrongPulseSaw,
                DacLeakage = pending.DacLeakage, Offset6581 = pending.Offset6581,
                DcbRes = pending.DcbRes, NoiseLevel = pending.NoiseLevel,
            };
        // A post-selection edit covered by the tune's own chip affects
        // future tunes only. A different effective B address still wins.
        if (_deferredSettings is { } edited && edited.ThirdSidAddress != _addressAtComparison
            && ForCurrentTune(edited).ThirdSidAddress == ForCurrentTune(other).ThirdSidAddress)
            other = other with { ThirdSidAddress = edited.ThirdSidAddress };
        return ApplySettings(other);
    }

    public string EndCompare()
    {
        if (Compared is null)
            return "There is no comparison running; E starts one.";
        CancelPendingSwitch();
        if (Player.CompareInfo.HeardOther)
        {
            EnsureReturnRender();
            string message = SelectCompared(false);
            if (_compareTarget == false)
            {
                _endAfterSwitch = true;
                return "Ending comparison when A reaches the current position. B keeps playing.";
            }
            if (Player.CompareInfo.HeardOther)
                return message;
        }
        Player.EndCompare();
        _compared = null;
        return "Comparison ended; playing your settings.";
    }

    private const string ReturnToAHelp = "Seek back to the shared part or press S, then X to end the comparison.";

    private void EnsureReturnRender()
    {
        AudioCacheInfo cache = Player.CacheInfo;
        // A failed A cannot reach any further, even if B finishes normally.
        // Keep its playable prefix. A cancelled A can still be restarted.
        if (cache.Rendering || cache.Complete || cache.LastResult < 0)
            return;
        if (TryStartPrerender().Failure is string failure)
            throw new InvalidOperationException($"PCM cache not started: {failure}");
    }

    private bool IsDifferent(SidPlaybackSettings other) =>
        ConfigOptions.Difference(ForCurrentTune(PlaybackSettings), ForCurrentTune(other)).Length > 0;

    /// <summary>The first thing anybody wants to hear: the tune on the other SID.</summary>
    private SidPlaybackSettings WithOtherChip() => PlaybackSettings with
    {
        DefaultSidModel = Player.CurrentInfo.EffectiveSidModel1 == "8580" ? 0 : 1,
        ForceSidModel = true,
    };

    private string SelectCompared(bool other)
    {
        try
        {
            if (!Player.SelectCompared(other))
            {
                _compareTarget = other;
                return other
                    ? $"Rendering B ({_difference}); it is heard as soon as it has come this far."
                    : "A, your settings, is heard as soon as its render has come this far.";
            }
        }
        catch (InvalidOperationException ex)
        {
            // Past the end of what is rendered, as a tune without a known length plays on.
            _compareTarget = null;
            if (!other && Player.CacheInfo is { Complete: false, LastResult: < 0 }
                && Player.CompareInfo.HeardOther)
                return $"{ex.Message} {ReturnToAHelp}";
            return ex.Message;
        }

        _compareTarget = null;
        if (!other)
            return "Hearing A, your settings. E goes to B.";
        var info = Player.CompareInfo;
        string prefix = info.LastResult < 0
            ? $" B ends at {Text.TimeFormat.Duration(info.Rendered)}: {info.LastError}."
            : string.Empty;
        return $"Hearing B: {_difference}{LoudnessNote(info)}.{prefix} E goes back to A, Y keeps B.";
    }

    private static string LoudnessNote(CompareInfo info)
    {
        if (info.DifferenceDb is not float db || Math.Abs(db) < 0.1f)
            return string.Empty;
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $" ({Math.Abs(db):0.0} dB {(db > 0 ? "louder" : "quieter")}, evened out)");
    }

    /// <summary>Changes over to B once it can be heard, or says why it never will. Null while there is nothing to say.</summary>
    private string? WatchComparison()
    {
        if (_compareTarget is not bool target)
            return null;
        CompareInfo info = HasTune ? Player.CompareInfo : new CompareInfo(false, false, false, false, default, 0, null, string.Empty);
        if (!info.Active)
        {
            CancelPendingSwitch();
            _compared = null;
            return null;
        }
        // A failed B may still cover this position. Let the same native
        // sample check decide as for a direct E, even after a late poll.
        // Avoid a native switch request, gain calculation and status text on
        // every UI tick while the target cannot possibly reach the cursor.
        // Once it can, the bridge checks the exact sample and fade reserve.
        if (target && info.Rendering && info.Rendered < Player.CurrentTime)
            return null;
        if (!target && Player.CacheInfo is { Rendering: true, Complete: false } a && a.Rendered < Player.CurrentTime)
            return null;
        string message = SelectCompared(target);
        if (_replaceAfterSwitch is SidPlaybackSettings draft && _compareTarget is null)
        {
            _replaceAfterSwitch = null;
            if (!Player.CompareInfo.HeardOther)
            {
                Player.EndCompare();
                return CompareWith(draft);
            }
        }
        if (_endAfterSwitch && _compareTarget is null)
        {
            _endAfterSwitch = false;
            if (!Player.CompareInfo.HeardOther)
                return EndCompare();
        }
        return _compareTarget is null ? message : null;
    }

    /// <summary>Renders B again after the voices have changed; it plays on meanwhile, as the cache does.</summary>
    private void RestartComparison()
    {
        if (Compared is SidPlaybackSettings other)
            Player.StartCompare(other, CacheFiles.TargetLength(Hvsc, Player.CurrentInfo));
    }
}
