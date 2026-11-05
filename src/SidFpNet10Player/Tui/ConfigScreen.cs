using SidFpNet10Player.Model;

namespace SidFpNet10Player.Tui;

/// <summary>The libsidplayfp/ReSIDfp configuration screen.</summary>
internal static class ConfigScreen
{
    private const int FirstOptionRow = 7;

    // Each at most 79 characters, so nothing is cut off on an 80-column terminal.
    // The notes used to run to 92-118 characters and lost their endings, the
    // SIDLite one before it said what it ignores.
    internal const string HelpLine = "Use ↑/↓ to select, ←/→ or Space to change, A/F10 apply, D defaults, Esc cancel.";
    internal const string ReloadNote = "Applying a change rewinds the tune; it plays again only if it was playing.";
    internal const string SidLiteNote = "SIDLite/cRSID ignores digiboost, sampling method, noise and filter/DAC options.";
    internal const string ReSidFpNote = "ReSIDfp is the high quality backend. The filter and DAC options apply to it.";
    internal const string DefaultsNote = "Safe for most tunes: PAL, 6581, tune SID addresses, resample interpolate.";

    /// <summary>
    /// Lets the user edit a copy of <paramref name="original"/>. Returns the edited
    /// settings, or null when the user cancelled or changed nothing. Applying is
    /// destructive (it discards the PCM cache and restarts the tune), so "nothing
    /// changed" must not come back as a value to apply.
    /// </summary>
    public static SidPlaybackSettings? Show(SidPlaybackSettings original)
    {
        IReadOnlyList<ConfigOption> options = ConfigOptions.All;
        SidPlaybackSettings settings = original with { };
        int selected = 0;

        // Clearing inside the render made the whole screen flash on every arrow key.
        // WriteAt already blanks each line it paints, so a clear is only needed when
        // arriving from another screen or when the window size changed under us.
        Console.Clear();
        ResizeTracker resize = ResizeTracker.Start();

        while (true)
        {
            if (resize.Changed())
                Console.Clear();

            Render(settings, selected);
            ConsoleKeyInfo key = Console.ReadKey(intercept: true);

            switch (key.Key)
            {
                case ConsoleKey.UpArrow:
                    selected = selected <= 0 ? options.Count - 1 : selected - 1;
                    break;

                case ConsoleKey.DownArrow:
                    selected = selected >= options.Count - 1 ? 0 : selected + 1;
                    break;

                case ConsoleKey.LeftArrow:
                    settings = options[selected].Change(settings, -1);
                    break;

                case ConsoleKey.RightArrow:
                case ConsoleKey.Spacebar:
                case ConsoleKey.Enter:
                    settings = options[selected].Change(settings, +1);
                    break;

                case ConsoleKey.D:
                    settings = new SidPlaybackSettings();
                    break;

                case ConsoleKey.A:
                case ConsoleKey.F10:
                    return settings == original ? null : settings;

                case ConsoleKey.Escape:
                case ConsoleKey.Q:
                    return null;
            }
        }
    }

    private static void Render(SidPlaybackSettings s, int selected)
    {
        IReadOnlyList<ConfigOption> options = ConfigOptions.All;

        Screen.Banner("SID emulation configuration");
        Screen.WriteAt(4, HelpLine, ConsoleTheme.Dim);
        Screen.WriteAt(5, ReloadNote, ConsoleTheme.Dim);

        // Scroll rather than paint past the bottom. WriteAt silently drops any row at
        // or past the window height, so on an 80x25 console the last option and the
        // whole Notes block were invisible while the cursor still moved onto them.
        int visible = Math.Clamp(Console.WindowHeight - FirstOptionRow - 5, 3, options.Count);
        int firstOption = options.Count <= visible
            ? 0
            : Math.Clamp(selected - (visible / 2), 0, options.Count - visible);

        int row = FirstOptionRow;
        for (int index = firstOption; index < firstOption + visible && index < options.Count; index++)
        {
            ConfigOption option = options[index];
            bool isSelected = index == selected;
            string value = option.Value(s) + option.Suffix(s, new TunableSupport(SidPlayer.HasReSidFp31Tunables, SidPlayer.HasReSidFp32Tunables));
            Screen.WriteAt(row++, $"{(isSelected ? "▶ " : "  ")}{option.Label,-28} {value}", isSelected ? ConsoleColor.White : ConsoleColor.Gray);
        }

        // Blank whatever the previous, possibly longer, page left behind.
        for (int blank = row; blank < FirstOptionRow + visible; blank++)
            Screen.WriteAt(blank, string.Empty, ConsoleColor.Gray);

        int notesRow = FirstOptionRow + visible;
        if (options.Count > visible)
        {
            int lastOption = Math.Min(firstOption + visible, options.Count);
            Screen.WriteAt(notesRow++, $"  showing {firstOption + 1}-{lastOption} of {options.Count}, ↑/↓ scrolls", ConsoleColor.DarkCyan);
        }

        bool sidLite = s.EmulationEngine == 1;
        Screen.WriteAt(notesRow, "Notes", ConsoleColor.Cyan);
        Screen.WriteAt(notesRow + 1, sidLite ? SidLiteNote : ReSidFpNote, ConsoleTheme.Dim);
        Screen.WriteAt(notesRow + 2, DefaultsNote, ConsoleTheme.Dim);
    }
}
