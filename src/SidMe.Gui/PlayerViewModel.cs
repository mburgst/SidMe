using System.Globalization;
using SidMe.App;
using SidMe.Config;
using SidMe.Hvsc;
using SidMe.Media;
using SidMe.Model;
using SidMe.Players;
using SidMe.Text;

namespace SidMe.Gui;

/// <summary>One line of the tune's details.</summary>
internal sealed record InfoRow(string Key, string Value);

/// <summary>The button of one voice.</summary>
internal sealed record VoiceButton(Voice Voice, string Label, bool IsOn, string Tip);

/// <summary>One entry of the play order list.</summary>
internal sealed record PlayOrderChoice(string Order, string Text)
{
    public override string ToString() => Text;
}

/// <summary>
/// What the window shows of a <see cref="PlayerSession"/>. Every command goes to the
/// session through the same <see cref="SessionDriver"/> the terminal UI uses; this
/// only copies the state out, on the UI thread, whenever the window's timer ticks.
/// </summary>
internal sealed class PlayerViewModel : ViewModel
{
    private static readonly TimeSpan SlowRefresh = TimeSpan.FromMilliseconds(500);

    private readonly SessionDriver _driver;
    private DateTime _slowRefreshedUtc;
    private bool _refreshing;

    public PlayerViewModel(PlayerSession session, string? status, Exception? error)
    {
        Session = session;
        _driver = new SessionDriver(session, new StatusLine());
        if (error is not null)
            _driver.Status.Fail(error);
        else
            _driver.Status.Set(status);

        Settings = new SettingsViewModel(this);
        Library = new LibraryViewModel(this);
        _driver.Start();
        Refresh(all: true);
    }

    public PlayerSession Session { get; }
    private long _shownSongGeneration;
    internal event Action? SongChanged;
    public SettingsViewModel Settings { get; }
    public LibraryViewModel Library { get; }

    // ---- commands ----------------------------------------------------------

    /// <summary>Runs a session command, shows what it says and refreshes everything.</summary>
    public void Run(Func<string?> command, bool needsTune = false)
    {
        _driver.Run(command, needsTune);
        Refresh(all: true);
    }

    public void Play(string file, int subtune = 0) => Run(() => Session.LoadTune(file, subtune));
    public bool PlayDropped(IReadOnlyList<string> paths)
    {
        bool accepted = false;
        Run(() => Session.PlayDropped(paths, out accepted));
        return accepted;
    }
    public void PlayFromList(IReadOnlyList<string> files, string file) => Run(() => Session.PlayFromList(files, file));
    public void ToggleFavourite()
    {
        // A context menu or another player may have refreshed the library
        // since this star was painted. Apply the action the user saw.
        if (_starFile is string file)
        {
            bool desired = !IsFavourite;
            Run(() => Session.SetFavourite(file, desired));
        }
        else
            Run(() => "Load a SID first.");
    }
    public void TogglePlay() => Run(Session.TogglePlay);
    public void Stop() => Run(Session.Stop);
    public void NextSubtune() => Run(() => Session.StepSubtune(+1), needsTune: true);
    public void PreviousSubtune() => Run(() => Session.StepSubtune(-1), needsTune: true);
    public void SelectSubtune(int subtune) => Run(() => Session.SelectSubtune(subtune), needsTune: true);
    public void SetFavourite(string file, bool desired) => Run(() => Session.SetFavourite(file, desired));

    /// <summary>Every song of the tune with its length, as the list to pick from shows them.</summary>
    public IReadOnlyList<string> SongList()
    {
        SidTuneInfo info = Session.Player.CurrentInfo;
        return [.. Enumerable.Range(1, info.Songs).Select(song => Session.LengthOf(song) is TimeSpan length
            // Sound effects last less than a second, and "0:00" says nothing about them.
            ? $"{song}   {(length < TimeSpan.FromSeconds(10) ? string.Create(CultureInfo.InvariantCulture, $"{length.TotalSeconds:0.0##} s") : TimeFormat.Length(length))}" : $"{song}")];
    }

    public void NextFile() => Run(() => Session.StepFile(+1));
    public void PreviousFile() => Run(() => Session.StepFile(-1));
    public void ToggleCompare() => Run(Session.ToggleCompare, needsTune: true);
    public void KeepCompared() => Run(Session.KeepCompared, needsTune: true);
    public void EndCompare() => Run(Session.EndCompare, needsTune: true);
    public void ToggleSource() => Run(Session.ToggleCacheSource, needsTune: true);
    public void ExportWav() => Run(Session.ExportWav, needsTune: true);
    public void CancelRender() => Run(Session.CancelRender);
    public void CancelCacheRender() => Run(Session.CancelCacheRender);
    public void ToggleAutoAdvance() => Run(Session.ToggleAutoAdvance);
    public void CyclePlayOrder() => Run(Session.CyclePlayOrder);
    public void ToggleVoice(Voice voice) => Run(() => Session.ToggleVoice(voice), needsTune: true);
    public void SoloVoice(Voice voice) => Run(() => Session.SoloVoice(voice), needsTune: true);
    public void AllVoices() => Run(Session.AllVoices, needsTune: true);
    public void VolumeUp() => Run(() => Session.AdjustVolume(+1));
    public void VolumeDown() => Run(() => Session.AdjustVolume(-1));
    public void SeekBy(double seconds) => Run(() => Session.Seek(TimeSpan.FromSeconds(seconds)), needsTune: true);
    public void SeekTo(double seconds) => Run(() => Session.Seek(TimeSpan.FromSeconds(seconds) - Session.Player.CurrentTime), needsTune: true);
    public void SetHvscRoot(string? folder)
    {
        Run(() => Session.SetHvscRoot(folder));
        Library.WatchHvsc();
    }

    /// <param name="folder">Where a new collection goes; null for the configured one.</param>
    public void UpdateHvsc(string? folder = null) => Run(() => Session.UpdateHvsc(folder));
    public void CancelHvsc() => Session.HvscDownload.Cancel();

    /// <summary>The command line's tune, or the last one, paused. The status stays when there is neither.</summary>
    public void RunStart(StartRequest start)
    {
        switch (start)
        {
            case StartRequest.PlayFile file:
                Play(file.Path, file.Subtune);
                break;
            case StartRequest.BrowseFolder folder:
                Library.Open(folder.Path);
                return;
            case StartRequest.Resume when Session.ResumeFile is string last:
                Run(() => Session.Reopen(last, Session.Config.LastSubtune));
                break;
        }

        Library.Open(Session.Views.Start());
    }

    /// <summary>Joins the system's media controls. Not from the constructor: the checks make many of these.</summary>
    public void UseMediaKeys() => UseMediaKeys(SystemMedia.Open);
    internal void UseMediaKeys(Func<Action<MediaCommand>, ISystemMedia?> open) => _driver.UseMediaKeys(open);
    public void LeaveMediaKeys() => _driver.Dispose();

    // ---- the timer ---------------------------------------------------------

    public void Tick()
    {
        try
        {
            bool changed = _driver.WatchPlayback() | _driver.SaveSettledSettings();
            bool slow = DateTime.UtcNow - _slowRefreshedUtc >= SlowRefresh;
            if (slow)
                changed |= _driver.ReportFinishedRender(Session.Player.CacheInfo);
            Refresh(all: slow || changed);
            Library.WatchHvsc();
        }
        catch (Exception ex)
        {
            _driver.Status.Fail(ex);
            ShowStatus();
        }
    }

    // ---- state -------------------------------------------------------------

    private bool _hasTune, _isPlaying, _autoAdvance, _fromCache, _rendering, _isError;
    private string _title = "", _subtitle = "", _file = "", _time = "", _song = "", _source = "", _audio = "", _status = "", _cache = "", _state = "";
    private double _position, _length = 1, _rendered, _volume;
    private PlayOrderChoice _playOrder = PlayOrderChoices[0];
    private IReadOnlyList<InfoRow> _info = [];
    private string _hvscText = "", _messages = "";

    private MemoryMap? _memory;
    private IReadOnlyList<VoiceButton> _voices = [];
    private bool _anyMuted;
    private VoiceSet _shownVoices;
    private (SidTuneInfo? Info, HvscTuneMetadata? Hvsc, SidHeader? Header, MusicRoutine? Routine) _shownTune;
    private int _shownMessages = -1;

    public IReadOnlyList<VoiceButton> Voices { get => _voices; private set => Set(ref _voices, value); }
    public bool AnyMuted { get => _anyMuted; private set => Set(ref _anyMuted, value); }

    private IReadOnlyList<InfoRow> _sheet = [];
    private IReadOnlyList<(string Key, string Value)>? _shownSheet;

    /// <summary>The measured data sheet, filled while its page is open.</summary>
    public IReadOnlyList<InfoRow> Sheet { get => _sheet; private set => Set(ref _sheet, value); }

    public void RefreshSheet()
    {
        IReadOnlyList<(string Key, string Value)> rows = Session.DataSheet();
        if (ReferenceEquals(rows, _shownSheet))
            return;
        _shownSheet = rows;
        Sheet = [.. rows.Select(row => new InfoRow(row.Key, row.Value))];
    }

    private string _compare = "", _compareNote = "";
    private string? _shownCompareNote;
    private bool _isComparing;

    /// <summary>The button that starts a comparison and changes over between its two sides.</summary>
    public string Compare { get => _compare; private set => Set(ref _compare, value); }
    public string CompareNote { get => _compareNote; private set => Set(ref _compareNote, value); }
    public bool IsComparing { get => _isComparing; private set => Set(ref _isComparing, value); }

    private bool _isFavourite;
    private string? _starFile;
    public bool IsFavourite { get => _isFavourite; private set => Set(ref _isFavourite, value); }
    private string _memoryTip = "";

    public MemoryMap? Memory { get => _memory; private set => Set(ref _memory, value); }
    public string MemoryTip { get => _memoryTip; private set => Set(ref _memoryTip, value); }
    public bool HasTune { get => _hasTune; private set => Set(ref _hasTune, value); }
    public bool IsPlaying { get => _isPlaying; private set => Set(ref _isPlaying, value); }
    public bool PlaysFromCache { get => _fromCache; private set => Set(ref _fromCache, value); }
    public bool IsRendering { get => _rendering; private set => Set(ref _rendering, value); }
    public bool IsError { get => _isError; private set => Set(ref _isError, value); }
    public string Title { get => _title; private set => Set(ref _title, value); }
    private string _windowTitle = "SidMe";
    public string WindowTitle { get => _windowTitle; private set => Set(ref _windowTitle, value); }
    public string Subtitle { get => _subtitle; private set => Set(ref _subtitle, value); }
    public string FileName { get => _file; private set => Set(ref _file, value); }
    public string Time { get => _time; private set => Set(ref _time, value); }
    public string Song { get => _song; private set => Set(ref _song, value); }
    public string Source { get => _source; private set => Set(ref _source, value); }
    public string Audio { get => _audio; private set => Set(ref _audio, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string Cache { get => _cache; private set => Set(ref _cache, value); }
    public string State { get => _state; private set => Set(ref _state, value); }
    public string HvscText { get => _hvscText; private set => Set(ref _hvscText, value); }
    public string Messages { get => _messages; private set => Set(ref _messages, value); }
    public IReadOnlyList<InfoRow> Info { get => _info; private set => Set(ref _info, value); }

    /// <summary>The end of the position slider: the song's length, or what the cache will hold.</summary>
    public double Length { get => _length; private set => Set(ref _length, value); }
    public double Rendered { get => _rendered; private set => Set(ref _rendered, value); }

    /// <summary>Seconds. The timer sets it; while <see cref="IsScrubbing"/>, only the slider does.</summary>
    public double Position { get => _position; set => Set(ref _position, value); }
    private long? _scrubSong;
    public bool IsScrubbing
    {
        get => _scrubSong == Session.SongGeneration;
        set => _scrubSong = value ? Session.SongGeneration : null;
    }

    /// <summary>Per cent, two-way: a move of the slider goes to the session in its own steps.</summary>
    public double Volume
    {
        get => _volume;
        set
        {
            if (_refreshing)
            {
                Set(ref _volume, value);
                return;
            }

            int steps = (int)Math.Round((value / 100 - Session.Volume) / PlayerSession.VolumeStep);
            if (steps != 0)
                Run(() => Session.AdjustVolume(steps));
        }
    }

    public static double MaxVolume => PlayerSession.MaxVolume * 100;

    public bool AutoAdvance
    {
        get => _autoAdvance;
        set
        {
            if (_refreshing)
                Set(ref _autoAdvance, value);
            else if (value != Session.AutoAdvance)
                ToggleAutoAdvance();
        }
    }

    public static IReadOnlyList<PlayOrderChoice> PlayOrderChoices { get; } =
    [
        new(PlayOrders.Folder, "Folder, then stop"),
        new(PlayOrders.FolderLoop, "Loop the folder"),
        new(PlayOrders.ShuffleFolder, "Shuffle the folder"),
        new(PlayOrders.ShuffleHvsc, "Shuffle all of HVSC"),
    ];

    public PlayOrderChoice PlayOrder
    {
        get => _playOrder;
        set
        {
            if (_refreshing)
            {
                Set(ref _playOrder, value);
                return;
            }

            if (value is null || (value.Order == Session.Config.PlayOrder && !Session.Config.PlayOrderDiffersOnDisk))
                return;
            Run(() => Session.SetPlayOrder(value.Order));
            Raise(nameof(PlayOrder));   // refused without a collection: the list goes back to what holds
        }
    }

    private void Refresh(bool all)
    {
        _refreshing = true;
        try
        {
            SidPlayer player = Session.Player;
            if (_shownSongGeneration != Session.SongGeneration)
            {
                _shownSongGeneration = Session.SongGeneration;
                SongChanged?.Invoke();
            }
            HasTune = player.HasTune;
            IsPlaying = HasTune && Session.PlaybackRequested;
            TimeSpan time = HasTune ? player.CurrentTime : TimeSpan.Zero;
            Time = PlayerText.Time(time, Session.CurrentSongLength);
            if (!IsScrubbing)
                Position = Math.Min(time.TotalSeconds, Length);

            if (all)
                RefreshSlow(player, time);
        }
        catch (Exception ex)
        {
            _driver.Status.Fail(ex);
        }
        finally
        {
            _refreshing = false;
        }

        ShowStatus();
    }

    private void RefreshSlow(SidPlayer player, TimeSpan time)
    {
        _slowRefreshedUtc = DateTime.UtcNow;
        SidTuneInfo info = player.CurrentInfo;
        AudioCacheInfo cache = player.CacheInfo;

        Title = HasTune ? info.Title : "No tune loaded";
        WindowTitle = HasTune ? $"{info.Title} – {info.Author} – SidMe" : "SidMe";
        Subtitle = HasTune ? $"{info.Author}  ·  {info.Released}" : "Pick one on the left, or drop a .sid file here";
        FileName = HasTune ? PlayerText.File(Session.CurrentFile) : string.Empty;
        Song = HasTune ? $"{info.CurrentSong} / {info.Songs}" : "–";
        State = PlayerText.State(HasTune, IsPlaying, info, Session.AutoAdvance, Session.CurrentSongLength is not null, Session.Config.PlayOrder, Session.Voices);
        ShowVoices(Session.Voices);

        // The length first: a slider clamps its value to its maximum.
        double length = (Session.CurrentSongLength ?? (cache.Total > TimeSpan.Zero ? cache.Total : TimeSpan.FromMinutes(3))).TotalSeconds;
        Length = length > 0 ? length : 1;
        if (!IsScrubbing)
            Position = Math.Min(time.TotalSeconds, Length);
        Rendered = Math.Min(cache.Rendered.TotalSeconds, Length);

        IsRendering = cache.Rendering;
        PlaysFromCache = cache.PlayingFromCache;
        var (note, heardOther) = Session.ComparisonStatus();
        IsComparing = note is not null;
        if (!ReferenceEquals(note, _shownCompareNote))
        {
            _shownCompareNote = note;
            CompareNote = note is null ? string.Empty : $"{char.ToUpperInvariant(note[0])}{note.AsSpan(1)}";
        }
        Compare = note is null ? "Compare A/B" : Session.IsReturnPending ? "Stay with B"
            : heardOther ? "Back to A" : Session.IsComparePending ? "Stay with A" : "Go to B";
        Source = cache.PlayingFromCache ? "PCM cache" : "Live emulation";
        Cache = "PCM cache: " + cache.ToShortString();
        Volume = Math.Round(Session.Volume * 100);
        AutoAdvance = Session.AutoAdvance;
        PlayOrder = PlayOrderChoices.FirstOrDefault(choice => choice.Order == Session.Config.PlayOrder) ?? PlayOrderChoices[0];

        string backend = player.AudioBackend == "Null" ? "no audio device, playing silently" : player.AudioBackend;
        Audio = $"{player.SampleRate / 1000} kHz {(player.Stereo ? "stereo" : "mono")}, {backend}  ·  ROMs {Session.Roms.Summary}";

        ShowTune(info);

        _starFile = HasTune ? Session.CurrentFile : null;
        IsFavourite = Library.RefreshLists(_starFile);
        Library.MarkPlaying(HasTune ? Session.CurrentFile : null);
        Settings.SessionChanged();
    }

    /// <summary>What changes only with the tune, its song or the collection, and is not worded anew twice a second.</summary>
    private void ShowTune(SidTuneInfo info)
    {
        var tune = (info, Session.Hvsc, Session.Header, Session.Routine);
        if (ReferenceEquals(tune.info, _shownTune.Info) && ReferenceEquals(tune.Hvsc, _shownTune.Hvsc)
            && ReferenceEquals(tune.Header, _shownTune.Header) && ReferenceEquals(tune.Routine, _shownTune.Routine))
            return;
        _shownTune = tune;

        Info = [.. PlayerText.TuneRows(info, Session.Hvsc, Session.Header, Session.Routine).Select(row => new InfoRow(row.Key, row.Value))];
        Memory = HasTune ? MemoryMap.For(info) : null;
        MemoryTip = MemoryBar.Tip(Memory);
        HvscText = HasTune ? string.Join('\n', Session.Hvsc.DescribeFor(info)) : "Load a tune to see its HVSC song lengths and STIL text.";
    }

    private void ShowVoices(VoiceSet set)
    {
        if (set == _shownVoices)
            return;
        _shownVoices = set;
        AnyMuted = set.Muted != 0;
        Voices = [.. set.Voices.Select(voice => new VoiceButton(voice,
            (set.Chips > 1 ? $"{voice.Chip + 1}." : string.Empty) + (voice.IsSamples ? "Digi" : $"{voice.Number + 1}"),
            !set.IsMuted(voice),
            $"{(voice.IsSamples ? "Samples played through the volume register" : voice.Name(set.Chips))}: click to mute, Shift-click or right-click to hear it alone"))];
    }

    private void ShowStatus()
    {
        StatusLine status = _driver.Status;
        IsError = status.Error is not null;
        Status = status.Error?.Message ?? (string.IsNullOrWhiteSpace(status.Message) ? "Ready." : status.Message);
        if (_shownMessages != status.Version)
        {
            _shownMessages = status.Version;
            Messages = string.Join('\n', status.History.Reverse());
        }
    }
}
