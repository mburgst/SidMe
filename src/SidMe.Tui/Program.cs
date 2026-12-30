using SidMe.App;
using SidMe.Tui;

// First, so --help works with the output redirected, and a mistyped command line
// says so before the screen is taken over.
StartRequest start = StartupArgs.Parse(args, Environment.CurrentDirectory);
if (start is StartRequest.ShowUsage usage)
{
    if (usage.Problem is not null)
        Console.Error.WriteLine(usage.Problem);
    (usage.Problem is null ? Console.Out : Console.Error).WriteLine(StartupArgs.Usage);
    return usage.Problem is null ? 0 : 3;
}

// This is a full-screen TUI driven by Console.ReadKey, so it needs a real console.
// Without this guard, redirecting stdout makes Console.CursorVisible throw an
// IOException before anything else runs, and the user gets a stack trace.
if (Console.IsOutputRedirected || Console.IsInputRedirected)
{
    Console.Error.WriteLine("SidMe is an interactive terminal player and needs a real console.");
    Console.Error.WriteLine("Run it directly instead of redirecting stdin or stdout.");
    return 2;
}

// Restore the terminal on Ctrl+C. Without this the cursor stays hidden and the
// code page stays at 65001 in the shell the user goes back to.
//
// Dispose the player before the process exits so the device stops and any
// running WAV export removes its partial file.
System.Text.Encoding originalOutputEncoding = Console.OutputEncoding;
PlayerSession? activeSession = null;
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = false;
    try { Volatile.Read(ref activeSession)?.Dispose(); } catch (Exception) { /* exiting anyway */ }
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
    Console.WriteLine("Check that the native folder beside the executable contains the SidMe miniaudio device library (sidfpbridge).");
    return 1;
}

Volatile.Write(ref activeSession, session);

try
{
    using (session)
        new PlayerApp(session, firstStatus, firstError, start).Run();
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
