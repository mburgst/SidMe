using SidMe.Config;
using SidMe.Model;

namespace SidMe.App;

/// <summary>The A/B comparison: the tune with the player's settings, A, and with other ones, B, at the same position.</summary>
internal sealed partial class PlayerSession
{
    /// <summary>What B is rendered with. Holds only while the bridge says a comparison is active.</summary>
    private SidPlaybackSettings? _compared;

    /// <summary>The side to be heard, true for B, as soon as its render has reached the position; <see cref="Poll"/> sees to it.</summary>
    private bool? _compareTarget;

    /// <summary>B has been asked for and is not ready to be heard.</summary>
    public bool IsComparePending => _compareTarget == true;

    /// <summary>The other settings while a comparison is on, null otherwise.</summary>
    public SidPlaybackSettings? Compared => _compared is not null && HasTune && Player.CompareInfo.Active ? _compared : null;

    /// <summary>What the player's state shows of a comparison, null without one.</summary>
    public string? CompareNote
    {
        get
        {
            if (Compared is not SidPlaybackSettings other)
                return null;
            string difference = ConfigOptions.Difference(Player.Settings, other);
            return Player.CompareInfo.HeardOther ? $"hearing B: {difference}"
                : IsComparePending ? $"B is being rendered: {difference}"
                : $"hearing A, your settings; B: {difference}";
        }
    }

    /// <summary>E: starts a comparison, with the settings of the last one, or changes over between A and B.</summary>
    public string ToggleCompare()
    {
        if (Compared is null)
            return CompareWith(Config.Compared is SidPlaybackSettings last && IsDifferent(last) ? last : WithOtherChip());

        if (_compareTarget is bool waiting)
        {
            _compareTarget = null;
            return waiting ? "Staying with A, your settings. E goes to B." : "Staying with B. E goes to A.";
        }
        return SelectCompared(!Player.CompareInfo.HeardOther);
    }

    /// <summary>Compares the player's settings with <paramref name="other"/>, which is heard as soon as it is ready.</summary>
    public string CompareWith(SidPlaybackSettings other)
    {
        if (!HasTune)
            return "Load a SID first.";
        other = SidPlaybackSettings.Normalize(other);
        if (!IsDifferent(other))
            return "Nothing to compare: these are the settings in use.";

        // The bridge swaps the samples out under a render with new settings.
        if (Player.CompareInfo.HeardOther)
            Player.EndCompare();

        // A must be there to go back to; X may have cancelled it.
        AudioCacheInfo cache = Player.CacheInfo;
        if (!cache.Rendering && !cache.Complete && !cache.PlayingFromCache && TryStartPrerender().Failure is string failure)
            return $"PCM cache not started: {failure}";

        Player.StartCompare(other, CacheFiles.TargetLength(Hvsc, Player.CurrentInfo));
        _compared = other;
        Config.Compared = other;
        return WithSaveWarning(SelectCompared(other: true), TrySaveConfig());
    }

    /// <summary>Takes B's settings for the player's own, as if they had been set in the configuration.</summary>
    public string KeepCompared() =>
        Compared is SidPlaybackSettings other ? ApplySettings(other) : "There is no comparison running; E starts one.";

    public string EndCompare()
    {
        if (Compared is null)
            return "There is no comparison running; E starts one.";
        _compareTarget = null;
        Player.EndCompare();
        return "Comparison ended; playing your settings.";
    }

    private bool IsDifferent(SidPlaybackSettings other) => ConfigOptions.Difference(Player.Settings, other).Length > 0;

    /// <summary>The first thing anybody wants to hear: the tune on the other SID.</summary>
    private SidPlaybackSettings WithOtherChip() => Player.Settings with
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
                    ? $"Rendering B ({ConfigOptions.Difference(Player.Settings, _compared!)}); it is heard as soon as it has come this far."
                    : "A, your settings, is heard as soon as its render has come this far.";
            }
        }
        catch (InvalidOperationException ex)
        {
            // Past the end of what is rendered, as a tune without a known length plays on.
            _compareTarget = null;
            return ex.Message;
        }

        _compareTarget = null;
        return other
            ? $"Hearing B: {ConfigOptions.Difference(Player.Settings, _compared!)}{LoudnessNote()}. E goes back to A, Y keeps B."
            : "Hearing A, your settings. E goes to B.";
    }

    private string LoudnessNote()
    {
        if (Player.CompareInfo.DifferenceDb is not float db || Math.Abs(db) < 0.1f)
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
            _compareTarget = null;
            return null;
        }
        if (target && info.LastResult < 0)
        {
            _compareTarget = null;
            throw new InvalidOperationException($"The other settings could not be rendered: {info.LastError}");
        }
        string message = SelectCompared(target);
        return _compareTarget is null ? message : null;
    }

    /// <summary>Renders B again after the voices have changed; it plays on meanwhile, as the cache does.</summary>
    private void RestartComparison()
    {
        if (Compared is SidPlaybackSettings other)
            Player.StartCompare(other, CacheFiles.TargetLength(Hvsc, Player.CurrentInfo));
    }
}
