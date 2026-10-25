using SidFpNet10Player.App;
using SidFpNet10Player.Tui;

// This is a full-screen TUI driven by Console.ReadKey, so it needs a real console.
// Without this guard, redirecting stdout makes Console.CursorVisible throw an
// IOException before anything else runs, and the user gets a stack trace.
if (Console.IsOutputRedirected || Console.IsInputRedirected)
{
    Console.Error.WriteLine("SidFpNet10Player is an interactive terminal player and needs a real console.");
    Console.Error.WriteLine("Run it directly instead of redirecting stdin or stdout.");
    return 2;
}

// Restore the terminal on Ctrl+C. Without this the cursor stays hidden and the
// code page stays at 65001 in the shell the user goes back to.
System.Text.Encoding originalOutputEncoding = Console.OutputEncoding;
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = false;
    Screen.Restore(originalOutputEncoding, clear: true);
};

Screen.TrySetup();

PlayerSession session;
string? firstStatus;
Exception? firstError;
try
{
    (session, firstStatus, firstError) = Startup.Open();
}
catch (Exception ex)
{
    // Creating the player is the one step that fails for packaging reasons, so
    // only here is the missing-library hint the likely explanation.
    Screen.Restore(originalOutputEncoding, clear: true);
    ConsoleTheme.WriteError("Fatal startup error:");
    Console.WriteLine(ex.Message);
    Console.WriteLine();
    Console.WriteLine("Most common cause: the native sidfpbridge library or libsidplayfp/libresidfp runtime DLLs are not beside the .NET executable.");
    return 1;
}

try
{
    using (session)
        new PlayerApp(session, firstStatus, firstError).Run();
}
catch (Exception ex)
{
    // The loop catches everything it can recover from, so whatever gets here
    // ends the session. Leave the message on screen to be read.
    Screen.Restore(originalOutputEncoding, clear: true);
    ConsoleTheme.WriteError("Fatal error:");
    Console.WriteLine(ex.Message);
    return 1;
}

Screen.Restore(originalOutputEncoding, clear: true);
return 0;
