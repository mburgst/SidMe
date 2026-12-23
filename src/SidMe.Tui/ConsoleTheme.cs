using System.Runtime.InteropServices;

namespace SidMe.Tui;

/// <summary>
/// The terminal in the amber of an old monochrome monitor. The views name an
/// ordinary colour for each meaning, and this turns it into a shade of amber: from
/// the 256-colour palette where the terminal has one, else the nearest of the
/// console's own. Errors alone keep a red of their own.
/// </summary>
public static class ConsoleTheme
{
    /// <summary>Secondary text: key columns, rules and the key hints.</summary>
    public const ConsoleColor Dim = ConsoleColor.DarkGray;

    private static bool _shades;
    private static uint? _oldMode;

    /// <summary>Finds out what the terminal can show.</summary>
    internal static void Setup() => _shades = OperatingSystem.IsWindows()
        ? TryEnableEscapes()
        : HasShades(Environment.GetEnvironmentVariable("TERM"), Environment.GetEnvironmentVariable("COLORTERM"));

    /// <summary>The bare names (xterm, screen, linux) stand for eight colours, the defaults of PuTTY, screen and the Linux console.</summary>
    internal static bool HasShades(string? term, string? colorTerm) =>
        (term ?? string.Empty).Contains("256color", StringComparison.Ordinal) || colorTerm is "truecolor" or "24bit";

    /// <summary>The index in the 256-colour palette.</summary>
    internal static int Shade(ConsoleColor colour) => colour switch
    {
        ConsoleColor.Black => 16,
        ConsoleColor.White => 222,
        ConsoleColor.Yellow or ConsoleColor.Cyan or ConsoleColor.Green => 220,
        ConsoleColor.DarkYellow or ConsoleColor.DarkCyan => 172,
        ConsoleColor.DarkGray => 136,
        ConsoleColor.Red => 203,
        _ => 214,
    };

    /// <summary>
    /// For a terminal of 8 or 16 colours. Nothing here may be dark gray: with eight
    /// colours that is black, and every hint, Q quit included, disappeared.
    /// </summary>
    internal static ConsoleColor Plain(ConsoleColor colour) => colour switch
    {
        ConsoleColor.Black or ConsoleColor.Red or ConsoleColor.White => colour,
        ConsoleColor.DarkGray or ConsoleColor.DarkYellow or ConsoleColor.DarkCyan => ConsoleColor.DarkYellow,
        _ => ConsoleColor.Yellow,
    };

    internal static void Set(ConsoleColor foreground, ConsoleColor? background = null)
    {
        // Black is what lies behind the text anyway, or the colour the user chose for it.
        if (background == ConsoleColor.Black)
            background = null;

        if (_shades)
        {
            Console.Write($"\e[38;5;{Shade(foreground)}m");
            if (background is ConsoleColor back)
                Console.Write($"\e[48;5;{Shade(back)}m");
            return;
        }

        Console.ForegroundColor = Plain(foreground);
        if (background is ConsoleColor plain)
            Console.BackgroundColor = Plain(plain);
    }

    internal static void Reset()
    {
        if (_shades)
            Console.Write("\e[0m");
        else
            Console.ResetColor();
    }

    /// <summary>Gives the console back the mode it had.</summary>
    internal static void Restore()
    {
        Reset();
        if (_oldMode is uint mode)
            SetConsoleMode(GetStdHandle(StdOutput), mode);
        (_oldMode, _shades) = (null, false);
    }

    public static void WriteHeader(string text) => WriteLine(text, ConsoleColor.Cyan);
    public static void WriteError(string text) => WriteLine(text, ConsoleColor.Red);
    public static void WriteSuccess(string text) => WriteLine(text, ConsoleColor.Green);
    public static void WriteDim(string text) => WriteLine(text, Dim);

    private static void WriteLine(string text, ConsoleColor colour)
    {
        Screen.ForgetRows();
        Set(colour);
        Console.Write(text);
        Reset();
        Console.WriteLine();
    }

    // Windows Terminal reads escape sequences as it is; the older console window
    // has to be asked, and one that refuses gets the plain colours.
    private const int StdOutput = -11;
    private const uint EnableVirtualTerminalProcessing = 4;

    private static bool TryEnableEscapes()
    {
        nint output = GetStdHandle(StdOutput);
        if (!GetConsoleMode(output, out uint mode))
            return false;
        if ((mode & EnableVirtualTerminalProcessing) != 0)
            return true;
        if (!SetConsoleMode(output, mode | EnableVirtualTerminalProcessing))
            return false;
        _oldMode = mode;
        return true;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int handle);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetConsoleMode(nint handle, out uint mode);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleMode(nint handle, uint mode);
}
