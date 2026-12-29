using SidMe.App;
using SidMe.Config;
using SidMe.Hvsc;
using SidMe.Model;
using SidMe.Players;
using SidMe.Text;

namespace SidMe.Tui;

/// <summary>
/// The main player screen. Paints everything once, then keeps the clock, state,
/// debug and cache rows current in place, so the screen never has to be cleared
/// while a tune plays.
/// </summary>
internal sealed class MainScreen
{
    private const int FileRow = 4;
    private const int StateRow = 5;
    private const int TimeRow = 6;
    private const int CacheRow = 7;
    private const int AudioRow = 8;
    private const int HvscRow = 9;
    private const int TuneHeaderRow = 11;
    private const int FirstInfoRow = 13;   // at 25 rows the memory map still fits

    /// <summary>Where the engine's counters are, below the tune's rows; null while the window has no room for them.</summary>
    private int? _nativeRow;

    private static readonly TimeSpan TimeRefresh = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan DebugRefresh = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// The longest a row goes without being written again in full. Rows are
    /// skipped while unchanged, and the terminal is shared: alsa-lib and JACK
    /// print their probe failures to it when the audio device is opened with no
    /// sound server, and output near the bottom scrolls every row. Unchanged
    /// rows kept that until the next dialog or resize.
    /// </summary>
    private static readonly TimeSpan FullRepaint = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The key hint, widest first; the first one that fits the window is shown.
    /// Every one ends with "Q quit" and the narrowest fits 80 columns: the old
    /// short form was 84 characters, so on an 80-column terminal it ended in a
    /// bare "Q", which was the only way to discover how to quit.
    /// </summary>
    internal static readonly string[] KeyHints =
    [
        "Keys    F1/? help  B/O browse  G files/HVSC  F find  Space play  S stop  N/P subtune  0-9 pick  PgUp/PgDn file  A auto-advance  Z order  +/- vol  C config  E compare  H root  D get HVSC  I info  W data sheet  L log  K WAV  M mode  U voices  ←/→ ↑/↓ seek  X cancel  R ROMs  Q quit",
        "Keys    F1 help B browse F find Space play S stop N/P subtune PgUp/PgDn file A auto +/- vol C config H root I info L log K WAV M mode ←/→ seek X cancel Q quit",
        "Keys  F1 help B load F find Spc play S stop N/P song PgUp/Dn file A auto +/- vol K WAV ←/→ seek C cfg H root Q quit",
        "Keys  F1 help B browse F find Space play S stop N/P subtune PgUp/PgDn file A auto C config Q quit",
        "Keys  F1 help B load Spc play S stop N/P song PgUp/Dn file A auto C cfg Q quit",
    ];

    private bool _needsPaint = true;
    private bool _clearFirst = true;
    private TimeSpan? _timeDrawn;
    private bool _playingDrawn;
    private DateTime _debugDrawnUtc = DateTime.MinValue;
    private DateTime _repaintedInFullUtc = DateTime.MinValue;

    public bool NeedsPaint => _needsPaint;

    /// <summary>
    /// Asks for a full repaint on the next pass. A clear is needed only when
    /// arriving from another view or after a resize, and clearing on every
    /// repaint made the screen flash on every keystroke.
    /// </summary>
    public void Invalidate(bool clear)
    {
        _needsPaint = true;
        _clearFirst |= clear;

        // Every dialog comes back through here, H's folder selector among them:
        // re-selecting the same root once its folder existed kept "[not found]".
        if (clear)
            _hvscRootText = null;
    }

    /// <summary>Paints the whole screen.</summary>
    public void Paint(PlayerSession session, StatusLine status)
    {
        // Every native read happens before anything is cleared. Painting used to
        // clear first, then fail halfway on a native call, and the error it threw
        // was never shown: the status row is painted last, and the next pass
        // cleared and failed again, 25 times a second.
        Snapshot snapshot;
        try
        {
            snapshot = Snapshot.Capture(session);
        }
        catch (Exception ex)
        {
            status.Fail(ex);
            PaintStatus(status);
            _needsPaint = false;
            return;
        }

        DateTime now = DateTime.UtcNow;
        if (_clearFirst)
        {
            Screen.Clear();
            _repaintedInFullUtc = now;
        }
        else if (now - _repaintedInFullUtc >= FullRepaint)
        {
            Screen.ForgetRows();
            _repaintedInFullUtc = now;
        }

        Screen.Banner("SidMe - libsidplayfp + libresidfp + miniaudio");
        // Blank rows are written too, so a full repaint leaves nothing standing
        // that something else printed there.
        Screen.WriteAt(FileRow - 1, string.Empty, ConsoleColor.Gray);

        Screen.WritePairAt(FileRow, "File", PlayerText.File(session.CurrentFile));
        Screen.WritePairAt(StateRow, "State", PlayerText.State(snapshot.HasTune, snapshot.Playing, session.Player.CurrentInfo, session.AutoAdvance, session.CurrentSongLength is not null, session.Config.PlayOrder, session.Voices));
        Screen.WritePairAt(TimeRow, "Time", PlayerText.Time(snapshot.Time, session.CurrentSongLength));
        Screen.WritePairAt(AudioRow, "Audio", AudioText(session));
        PaintHvsc(session);
        PaintCache(session, snapshot.Cache);
        Screen.WriteAt(HvscRow + 1, string.Empty, ConsoleColor.Gray);

        Screen.WriteAt(TuneHeaderRow, "Tune information", ConsoleColor.Cyan);
        Screen.DrawLineAt(TuneHeaderRow + 1);
        _nativeRow = PaintTuneInfo(session.Player.CurrentInfo, session.Hvsc, session.Header, session.Routine,
        [
            ("Config", snapshot.Settings.ToOneLineSummary()),
            ("ROMs", $"{session.Roms.Summary} [{session.Roms.SourceDirectory}]"),
            ("Native", snapshot.Debug.ToShortString()),
        ]);

        PaintStatus(status);
        Screen.WriteAt(KeysRow, KeyHints.FirstOrDefault(hint => hint.Length < Console.WindowWidth) ?? KeyHints[^1], ConsoleTheme.Dim);

        // The bottom row too, written one column short like every row so it never
        // scrolls: output that scrolled the window leaves its last line there.
        if (BottomRowFree(Console.WindowHeight))
            Screen.WriteAt(Console.WindowHeight - 1, string.Empty, ConsoleColor.Gray);

        _clearFirst = false;
        _needsPaint = false;
        _timeDrawn = snapshot.Time;
        _playingDrawn = snapshot.Playing;
    }

    /// <summary>
    /// Keeps the live rows current between full paints. Returns the cache state
    /// whenever it refreshed the cache row, for the caller to watch for a render
    /// that has finished; null otherwise.
    /// </summary>
    public AudioCacheInfo? Tick(PlayerSession session)
    {
        if (DateTime.UtcNow - _repaintedInFullUtc >= FullRepaint)
        {
            _needsPaint = true;
            return null;
        }

        if (session.HvscDownload.Note != _downloadDrawn)
            PaintHvsc(session);

        if (!session.HasTune)
            return null;

        SidPlayer player = session.Player;
        TimeSpan currentTime = player.CurrentTime;
        bool playing = session.PlaybackRequested;

        if (playing != _playingDrawn)
        {
            Screen.WritePairAt(StateRow, "State", PlayerText.State(hasTune: true, playing, player.CurrentInfo, session.AutoAdvance, session.CurrentSongLength is not null, session.Config.PlayOrder, session.Voices));
            _playingDrawn = playing;
        }

        if (_timeDrawn is not TimeSpan drawn || (currentTime - drawn).Duration() >= TimeRefresh)
        {
            Screen.WritePairAt(TimeRow, "Time", PlayerText.Time(currentTime, session.CurrentSongLength));
            _timeDrawn = currentTime;
        }

        if (DateTime.UtcNow - _debugDrawnUtc < DebugRefresh)
            return null;

        if (_nativeRow is int native)
            Screen.WritePairAt(native, "Native", player.AudioDebug.ToShortString());
        AudioCacheInfo cache = player.CacheInfo;
        PaintCache(session, cache);
        _debugDrawnUtc = DateTime.UtcNow;
        return cache;
    }

    /// <summary>The cache, or the comparison while there is one: that is what the ears want to know then.</summary>
    private static void PaintCache(PlayerSession session, AudioCacheInfo cache)
    {
        if (session.CompareNote is string note)
            Screen.WritePairAt(CacheRow, "Compare", note);
        else
            Screen.WritePairAt(CacheRow, "PCM cache", cache.ToShortString());
    }

    private string? _downloadDrawn;

    /// <summary>The databases in use, or how far a download of them has got.</summary>
    private void PaintHvsc(PlayerSession session)
    {
        _downloadDrawn = session.HvscDownload.Note;
        Screen.WritePairAt(HvscRow, "HVSC", _downloadDrawn is string note
            ? $"{note.Replace("HVSC: ", string.Empty)} (X cancels)"
            : $"{session.Hvsc.GetDatabaseSummary()} | root {HvscRootText(session)}");
    }

    private const string StatusLabel = "Status  ";

    /// <summary>
    /// Paints the status, over two rows when the window has them: from 21 rows the
    /// row above the status is otherwise blank. One 80-column row left about 70
    /// columns for a message, and a save warning, a skipped-files note or the name
    /// of the next tune after a routine first sentence was simply not there.
    /// </summary>
    public static void PaintStatus(StatusLine status)
    {
        (string text, ConsoleColor colour) = status.Error is not null
            ? ("Error: " + status.Error.Message, ConsoleColor.Red)
            : !string.IsNullOrWhiteSpace(status.Message)
                ? (status.Message, ConsoleColor.Green)
                : ("Ready.", ConsoleTheme.Dim);

        if (UpperStatusRow is not int upper)
        {
            Screen.WriteAt(StatusRow, StatusLabel + text, colour);
            return;
        }

        foreach ((int row, string line) in StatusLines(text, Console.WindowWidth - 1, upper, StatusRow))
            Screen.WriteAt(row, line, colour);
    }

    /// <summary>
    /// The rows a status message is painted on, label and indent included: one
    /// line on the lower row with the upper one blank, or two lines, the second
    /// ending in "…" when even that was not enough.
    /// </summary>
    internal static IReadOnlyList<(int Row, string Line)> StatusLines(string text, int width, int upperRow, int lowerRow)
    {
        string indent = new(' ', StatusLabel.Length);
        int textWidth = Math.Max(10, width - StatusLabel.Length);
        // Filling rows: a path longer than a row, which most WAV paths are, used to
        // start the second row and was cut there, with the first row nearly empty.
        List<string> wrapped = TextDialog.WrapLines([SidCharset.ForDisplay(text)], textWidth, fillRows: true);

        if (wrapped.Count <= 1)
            return [(upperRow, string.Empty), (lowerRow, StatusLabel + text)];

        string second = wrapped[1];
        if (wrapped.Count > 2)
            second = TextColumns.Clip(second, textWidth - 1) + "…";
        return [(upperRow, StatusLabel + wrapped[0]), (lowerRow, indent + second)];
    }

    // Floored below the fixed block at the top. On a very short console these
    // used to land on the cache row, which overwrites them twice a second,
    // which silently destroyed the app's only error channel.
    private static int StatusRow => Math.Max(TuneHeaderRow, Console.WindowHeight - 3);

    /// <summary>The second status row, the one between the tune information and the status, when the window has it.</summary>
    private static int? UpperStatusRow => Console.WindowHeight >= 21 ? Console.WindowHeight - 4 : null;
    private static int KeysRow => KeysRowFor(Console.WindowHeight);
    private static int KeysRowFor(int height) => Math.Max(TuneHeaderRow + 1, height - 2);
    private static int LastInfoRowFor(int height) => Math.Max(FirstInfoRow, height - 5);

    /// <summary>
    /// Whether the bottom row is below every row a paint writes, and so free to be
    /// blanked. At 14 rows the tune information's Title is there, and was blanked
    /// over it. The status rows always sit above the keys row.
    /// </summary>
    internal static bool BottomRowFree(int height) =>
        height - 1 > Math.Max(KeysRowFor(height), LastInfoRowFor(height));

    /// <param name="technical">What says nothing about the tune: below it, where the window is tall enough.</param>
    /// <returns>The row of the last technical entry, or null when it did not fit.</returns>
    private static int? PaintTuneInfo(SidTuneInfo info, HvscTuneMetadata hvsc, SidHeader? header, MusicRoutine? routine, (string Key, string Value)[] technical)
    {
        int row = FirstInfoRow;
        int lastInfoRow = LastInfoRowFor(Console.WindowHeight);

        foreach ((string key, string value) in PlayerText.TuneRows(info, hvsc, header, routine))
        {
            if (row > lastInfoRow)
                break;
            Screen.WritePairAt(row++, key, value);

            // The map under its numbers, and the addresses under the map.
            if (key == "Memory" && row <= lastInfoRow && MemoryMap.For(info) is MemoryMap map)
            {
                Screen.WritePairAt(row++, string.Empty, map.DrawLabelled());
                if (row <= lastInfoRow)
                    Screen.WritePairAt(row++, string.Empty, MemoryMap.Scale);
            }
        }

        if (row < lastInfoRow)
            Screen.WriteAt(row++, string.Empty, ConsoleColor.Gray);
        int shown = 0;
        for (; shown < technical.Length && row <= lastInfoRow; shown++)
            Screen.WritePairAt(row++, technical[shown].Key, technical[shown].Value);
        int? last = shown == technical.Length ? row - 1 : null;

        // A tall window has room left over below the list.
        while (row <= lastInfoRow)
            Screen.WriteAt(row++, string.Empty, ConsoleColor.Gray);
        return last;
    }

    /// <summary>
    /// What the Audio row says on miniaudio's null backend, widest first; the first
    /// that fits is shown, as with <see cref="KeyHints"/>. At 80 columns the long
    /// one was cut to "playing silentl", and the way out never showed.
    /// </summary>
    internal static readonly string[] SilentNotes =
    [
        "no audio device, playing silently (Space twice or the next load tries again)",
        "no audio device, silent (Space twice or a load retries)",
        "no audio device, silent",
    ];

    internal static string AudioText(PlayerSession session) =>
        AudioText(session.Player.SampleRate, session.Player.Stereo, session.Volume, session.Player.AudioBackend,
            room: Console.WindowWidth - 1 - Screen.KeyWidth);

    /// <summary>
    /// Rate, channels, volume and the output backend, in <paramref name="room"/>
    /// columns. With no audio device miniaudio opens its null backend, which plays
    /// silently in real time: the screen said Playing, with a running clock, and
    /// nothing said why nothing was heard.
    /// </summary>
    internal static string AudioText(int sampleRate, bool stereo, float volume, string backend, int room)
    {
        string head = $"{sampleRate} Hz, {(stereo ? "stereo" : "mono")}, volume {(int)Math.Round(volume * 100)}%, ";
        if (backend != "Null")
            return head + backend;

        return head + (SilentNotes.FirstOrDefault(note => head.Length + note.Length <= room) ?? SilentNotes[^1]);
    }

    /// <summary>
    /// The root as shown, worked out again only when the root or the tune changes,
    /// or after a dialog. Every key repaints, and the check behind it is a
    /// file-system call: with the root on a network share that had gone, each +,
    /// - or Space waited for the share's timeout.
    /// </summary>
    internal string HvscRootText(PlayerSession session)
    {
        (string? Root, string? File) key = (session.Config.HvscRootFolder, session.CurrentFile);
        if (_hvscRootText is not { } cached || cached.Key != key)
            _hvscRootText = cached = (key, FormatHvscRoot(key.Root));
        return cached.Text;
    }

    private ((string? Root, string? File) Key, string Text)? _hvscRootText;

    private static string FormatHvscRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "<not set>";

        string trimmed = path.Trim();
        string? existing = HvscDatabaseLocator.NormalizeExistingDirectory(trimmed);
        return existing is null ? trimmed + " [not found]" : existing;
    }

    /// <summary>Everything a full paint reads from the native player, read up front.</summary>
    private sealed record Snapshot(
        bool HasTune,
        bool Playing,
        TimeSpan Time,
        AudioDebugInfo Debug,
        SidPlaybackSettings Settings,
        AudioCacheInfo Cache)
    {
        public static Snapshot Capture(PlayerSession session)
        {
            SidPlayer player = session.Player;
            bool hasTune = player.HasTune;
            return new Snapshot(
                hasTune,
                session.PlaybackRequested,
                hasTune ? player.CurrentTime : TimeSpan.Zero,
                player.AudioDebug,
                player.Settings,
                player.CacheInfo);
        }
    }
}
