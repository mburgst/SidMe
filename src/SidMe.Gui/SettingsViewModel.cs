using SidMe.Config;
using SidMe.Model;

namespace SidMe.Gui;

/// <summary>One emulation option, from the same table as the terminal UI's configuration screen.</summary>
internal sealed class SettingRow(ConfigOption option, SettingsViewModel owner) : ViewModel
{
    public string Label => option.Label;
    public string Value => option.Value(owner.Edited);
    public string Note => option.Suffix(owner.Edited).Trim();
    public void Next() => owner.Edited = option.Change(owner.Edited, +1);
    public void Previous() => owner.Edited = option.Change(owner.Edited, -1);
    public void Refresh() => Raise(string.Empty);
}

/// <summary>The settings being edited; nothing reaches the player before Apply.</summary>
internal sealed class SettingsViewModel : ViewModel
{
    private readonly PlayerViewModel _player;
    private SidPlaybackSettings _applied;
    private SidPlaybackSettings _edited;

    public SettingsViewModel(PlayerViewModel player)
    {
        _player = player;
        _applied = _edited = player.Session.PlaybackSettings;
        Rows = [.. ConfigOptions.All.Select(option => new SettingRow(option, this))];
    }

    public IReadOnlyList<SettingRow> Rows { get; }

    public SidPlaybackSettings Edited
    {
        get => _edited;
        set
        {
            _edited = value;
            foreach (SettingRow row in Rows)
                row.Refresh();
            Raise(nameof(IsChanged));
        }
    }

    public bool IsChanged => _edited != _applied;

    public void Apply()
    {
        SidPlaybackSettings edited = SidPlaybackSettings.Normalize(Edited);
        if (edited != Edited)
            Edited = edited;
        _player.Run(() => _player.Session.ApplySettings(edited));
    }

    /// <summary>Hears the edited settings beside the ones in use, without applying them.</summary>
    public void Compare()
    {
        SidPlaybackSettings edited = Edited;
        _player.Run(() => _player.Session.CompareWith(edited), needsTune: true);
    }

    public void Revert() => Edited = _applied;
    public void Defaults() => Edited = new SidPlaybackSettings();

    /// <summary>Takes over what the player has; an edit that is not applied yet stays.</summary>
    public void SessionChanged()
    {
        SidPlaybackSettings now = _player.Session.PlaybackSettings;
        if (now == _applied)
            return;

        bool untouched = _edited == _applied;
        _applied = now;
        // The bridge normalises what it is given, so compare after it has.
        Edited = untouched || SidPlaybackSettings.Normalize(_edited) == now ? now : _edited;
    }
}
