using SidFpNet10Player.App;
using SidFpNet10Player.Hvsc;
using SidFpNet10Player.Model;
using SidFpNet10Player.Text;

namespace SidFpNet10Player.Tui;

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
    private const int AudioRow = 7;
    private const int NativeRow = 8;
    private const int RomsRow = 9;
    private const int ConfigRow = 10;
    private const int HvscRow = 11;
    private const int CacheRow = 12;
    private const int TuneHeaderRow = 14;
    private const int FirstInfoRow = 16;

    private static readonly TimeSpan TimeRefresh = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan DebugRefresh = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// The key hint, widest first; the first one that fits the window is shown.
    /// Every one ends with "Q quit" and the narrowest fits 80 columns: the old
    /// short form was 84 characters, so on an 80-column terminal it ended in a
    /// bare "Q", which was the only way to discover how to quit.
    /// </summary>
    internal static readonly string[] KeyHints =
    [
        "Keys    B/O browse  Space play  S stop  N/P subtune  PgUp/PgDn file  A auto-advance  +/- vol  C config  H root  I info  K WAV  M mode  ←/→ seek  X cancel  Q quit",
        "Keys    B browse Space play S stop N/P subtune PgUp/PgDn file A auto +/- vol C config H root I info K WAV M mode ←/→ seek X cancel Q quit",
        "Keys  B browse Space play S stop N/P subtune PgUp/PgDn file A auto C config I info Q quit",
        "Keys  B load Spc play S stop N/P song PgUp/Dn file A auto C cfg I info Q quit",
    ];

    private bool _needsPaint = true;
    private bool _clearFirst = true;
    private TimeSpan? _timeDrawn;
    private bool _playingDrawn;
    private DateTime _debugDrawnUtc = DateTime.MinValue;

    public bool NeedsPaint => _needsPaint;

    /// <summary>
    /// Asks for a full repaint on the next pass. A clear is needed only when
    /// arriving from another view or after a resize: the paint leaves a few
    /// separator rows untouched, and clearing on every repaint made the screen
    /// flash on every keystroke.
    /// </summary>
    public void Invalidate(bool clear)
    {
        _needsPaint = true;
        _clearFirst |= clear;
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

        if (_clearFirst)
            Console.Clear();

        Screen.Banner("SidFpNet10Player - libsidplayfp + libresidfp + miniaudio");

        Screen.WritePairAt(FileRow, "File", session.CurrentFile ?? "<none loaded>");
        Screen.WritePairAt(StateRow, "State", StateText(snapshot.HasTune, snapshot.Playing, session.AutoAdvance));
        Screen.WritePairAt(TimeRow, "Time", TimeText(snapshot.Time, session.CurrentSongLength));
        Screen.WritePairAt(AudioRow, "Audio", $"{session.Player.SampleRate} Hz, {(session.Player.Stereo ? "stereo" : "mono")}, volume {(int)Math.Round(session.Volume * 100)}%");
        Screen.WritePairAt(NativeRow, "Native", snapshot.Debug.ToShortString());
        Screen.WritePairAt(RomsRow, "ROMs", $"{session.Roms.Summary} [{session.Roms.SourceDirectory}]");
        Screen.WritePairAt(ConfigRow, "Config", snapshot.Settings.ToOneLineSummary());
        Screen.WritePairAt(HvscRow, "HVSC", $"{session.Hvsc.GetDatabaseSummary()} | root {FormatHvscRoot(session.Config.HvscRootFolder)}");
        Screen.WritePairAt(CacheRow, "PCM cache", snapshot.Cache.ToShortString());

        Screen.WriteAt(TuneHeaderRow, "Tune information", ConsoleColor.Cyan);
        Screen.DrawLineAt(TuneHeaderRow + 1);
        PaintTuneInfo(session.Player.CurrentInfo, session.Hvsc);

        PaintStatus(status);
        Screen.WriteAt(KeysRow, KeyHints.FirstOrDefault(hint => hint.Length < Console.WindowWidth) ?? KeyHints[^1], ConsoleTheme.Dim);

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
        if (!session.HasTune)
            return null;

        SidPlayer player = session.Player;
        TimeSpan currentTime = player.CurrentTime;
        bool playing = player.IsPlaying;

        if (playing != _playingDrawn)
        {
            Screen.WritePairAt(StateRow, "State", StateText(hasTune: true, playing, session.AutoAdvance));
            _playingDrawn = playing;
        }

        if (_timeDrawn is not TimeSpan drawn || (currentTime - drawn).Duration() >= TimeRefresh)
        {
            Screen.WritePairAt(TimeRow, "Time", TimeText(currentTime, session.CurrentSongLength));
            _timeDrawn = currentTime;
        }

        if (DateTime.UtcNow - _debugDrawnUtc < DebugRefresh)
            return null;

        Screen.WritePairAt(NativeRow, "Native", player.AudioDebug.ToShortString());
        AudioCacheInfo cache = player.CacheInfo;
        Screen.WritePairAt(CacheRow, "PCM cache", cache.ToShortString());
        _debugDrawnUtc = DateTime.UtcNow;
        return cache;
    }

    /// <summary>Repaints only the status row.</summary>
    public static void PaintStatus(StatusLine status)
    {
        if (status.Error is not null)
            Screen.WriteAt(StatusRow, "Status  Error: " + status.Error.Message, ConsoleColor.Red);
        else if (!string.IsNullOrWhiteSpace(status.Message))
            Screen.WriteAt(StatusRow, "Status  " + status.Message, ConsoleColor.Green);
        else
            Screen.WriteAt(StatusRow, "Status  Ready.", ConsoleTheme.Dim);
    }

    // Floored below the fixed block at rows 0-12. On a very short console these
    // used to land on row 12, where the cache row overwrites them twice a second,
    // which silently destroyed the app's only error channel.
    private static int StatusRow => Math.Max(TuneHeaderRow, Console.WindowHeight - 3);
    private static int KeysRow => Math.Max(TuneHeaderRow + 1, Console.WindowHeight - 2);

    private static void PaintTuneInfo(SidTuneInfo info, HvscTuneMetadata hvsc)
    {
        int row = FirstInfoRow;
        int lastInfoRow = Math.Max(FirstInfoRow, Console.WindowHeight - 5);

        void Info(string key, string value)
        {
            if (row > lastInfoRow)
                return;

            Screen.WritePairAt(row++, key, value);
        }

        Info("Title", info.Title);
        Info("Author", info.Author);
        Info("Released", info.Released);
        Info("Format", info.Format);
        Info("Songs", info.Songs == 0 ? "-" : $"{info.CurrentSong}/{info.Songs} (default {info.StartSong})");
        Info("Song length", info.Songs == 0 ? "-" : hvsc.GetLengthSummary(info.CurrentSong));
        Info("Clock", info.Clock);
        Info("Speed", info.Speed);
        Info("Compatibility", info.Compatibility);
        Info("SID chips", info.SidChips == 0 ? "-" : $"{info.SidChips} declared, {info.InstalledSids} installed");
        Info("SID model(s)", info.DescribeSidModels());
        Info("SID base(s)", $"{ConsoleTheme.HexSidBase(info.SidBase1)}, {ConsoleTheme.HexSidBase(info.SidBase2)}, {ConsoleTheme.HexSidBase(info.SidBase3)}");
        Info("Load/Init/Play", $"{ConsoleTheme.Hex16(info.LoadAddress)} / {ConsoleTheme.Hex16(info.InitAddress)} / {ConsoleTheme.Hex16(info.PlayAddress)}");
        Info("Data length", info.DataFileLength == 0 ? "-" : $"file {info.DataFileLength:N0} bytes, C64 payload {info.C64DataLength:N0} bytes");
        Info("MD5", info.Md5);
    }

    private static string StateText(bool hasTune, bool playing, bool autoAdvance) =>
        (hasTune ? (playing ? "Playing" : "Stopped/Paused") : "No tune")
        + (autoAdvance ? ", auto-advance on" : ", auto-advance off");

    /// <summary>
    /// The clock, followed by the song's HVSC length when there is one. The length
    /// was only on the Song length info row, which an 80x25 terminal does not show.
    /// </summary>
    internal static string TimeText(TimeSpan time, TimeSpan? length) =>
        length is TimeSpan l ? $"{TimeFormat.ClockTenths(time)} / {TimeFormat.ClockTenths(l)}" : TimeFormat.ClockTenths(time);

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
                player.IsPlaying,
                hasTune ? player.CurrentTime : TimeSpan.Zero,
                player.AudioDebug,
                player.Settings,
                player.CacheInfo);
        }
    }
}
