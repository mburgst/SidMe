namespace SidFpNet10Player.Tui;

public static class ConsoleTheme
{
    /// <summary>
    /// The colour of secondary text: key columns, rules and the key hints. On Unix
    /// .NET turns a ConsoleColor into an ANSI index modulo the colour count terminfo
    /// gives for TERM, so on an 8-colour terminal (TERM=xterm, screen or linux: the
    /// defaults of PuTTY, tmux, GNU screen and the Linux console) DarkGray became
    /// black, and on the usual black background every hint, Q quit included,
    /// disappeared. Gray there. COLORTERM is not consulted, because .NET does not
    /// consult it either.
    /// </summary>
    public static ConsoleColor Dim { get; } = ResolveDim(Environment.GetEnvironmentVariable("TERM"), OperatingSystem.IsWindows());

    internal static ConsoleColor ResolveDim(string? term, bool isWindows)
    {
        if (isWindows)
            return ConsoleColor.DarkGray;

        string name = term ?? string.Empty;
        bool sixteenOrMore = name.Contains("256color", StringComparison.Ordinal)
            || name.Contains("88color", StringComparison.Ordinal)
            || name.Contains("16color", StringComparison.Ordinal);
        return sixteenOrMore ? ConsoleColor.DarkGray : ConsoleColor.Gray;
    }

    public static void WriteHeader(string text)
    {
        Screen.ForgetRows();
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine(text);
        Console.ResetColor();
    }

    public static void WriteError(string text)
    {
        Screen.ForgetRows();
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine(text);
        Console.ResetColor();
    }

    public static void WriteSuccess(string text)
    {
        Screen.ForgetRows();
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine(text);
        Console.ResetColor();
    }

    public static void WriteDim(string text)
    {
        Screen.ForgetRows();
        Console.ForegroundColor = Dim;
        Console.WriteLine(text);
        Console.ResetColor();
    }

    public static string Hex16(ushort value) => "$" + value.ToString("X4");
    public static string HexSidBase(ushort value) => value == 0 ? "-" : Hex16(value);
}
