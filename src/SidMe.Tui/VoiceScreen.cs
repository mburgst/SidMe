using SidMe.App;
using SidMe.Model;

namespace SidMe.Tui;

/// <summary>Mutes voices or plays one alone, heard at once while the screen is open.</summary>
internal static class VoiceScreen
{
    private const int FirstRow = 6;
    internal const string HelpLine = "↑/↓ select  Space mute  S solo  1-9 mute  A all on  Esc close";

    public static void Show(PlayerSession session, IDialogHost? host = null)
    {
        int selected = 0;
        string? said = null;
        string? file = session.CurrentFile;
        Screen.Clear();
        ResizeTracker resize = ResizeTracker.Start();

        while (true)
        {
            // Auto-advance goes on while the screen is open.
            if (session.CurrentFile != file)
            {
                file = session.CurrentFile;
                said = null;
            }
            Voice[] voices = [.. session.Voices.Voices];
            if (voices.Length == 0)
                return;
            selected = Math.Clamp(selected, 0, voices.Length - 1);

            if (resize.Changed())
                Screen.Clear();
            Render(session.Voices, voices, selected, said);

            if (DialogInput.ReadKey(host) is not ConsoleKeyInfo key)
                continue;
            if (key.Key is ConsoleKey.Escape or ConsoleKey.Q or ConsoleKey.U)
                return;

            try
            {
                if (key.Key == ConsoleKey.UpArrow)
                    selected = (selected + voices.Length - 1) % voices.Length;
                else if (key.Key == ConsoleKey.DownArrow)
                    selected = (selected + 1) % voices.Length;
                else if (Press(key, session.Voices, voices, selected) is VoiceSet changed)
                    said = session.SetVoices(changed);
            }
            catch (InvalidOperationException ex)
            {
                said = ex.Message;
            }
        }
    }

    /// <summary>The set a key makes of the voices, null when it changes none. Digits count down the list.</summary>
    internal static VoiceSet? Press(ConsoleKeyInfo key, VoiceSet set, IReadOnlyList<Voice> voices, int selected)
    {
        if (key.KeyChar is >= '1' and <= '9')
            return key.KeyChar - '1' < voices.Count ? set.Toggle(voices[key.KeyChar - '1']) : null;
        return key.Key switch
        {
            ConsoleKey.Spacebar or ConsoleKey.Enter or ConsoleKey.M => set.Toggle(voices[selected]),
            ConsoleKey.S => set.Solo(voices[selected]),
            ConsoleKey.A => set with { Muted = 0 },
            _ => null,
        };
    }

    private static void Render(VoiceSet set, Voice[] voices, int selected, string? said)
    {
        Screen.Banner("Voices");
        Screen.WriteAt(4, HelpLine, ConsoleTheme.Dim);

        int visible = Math.Clamp(Console.WindowHeight - FirstRow - 4, 1, voices.Length);
        int first = Math.Clamp(selected - visible / 2, 0, voices.Length - visible);
        int row = FirstRow;
        for (int i = first; i < first + visible; i++)
        {
            string name = voices[i].Name(set.Chips);
            Screen.WriteAt(row++, $"{(i == selected ? "▶" : " ")} {i + 1,2}  {char.ToUpperInvariant(name[0]) + name[1..],-16} {(set.IsMuted(voices[i]) ? "muted" : "plays")}",
                i == selected ? ConsoleColor.White : set.IsMuted(voices[i]) ? ConsoleTheme.Dim : ConsoleColor.Gray);
        }
        Screen.WriteAt(row++, string.Empty, ConsoleColor.Gray);
        Screen.WriteAt(row, said ?? set.Describe(), ConsoleColor.Green);
    }
}
