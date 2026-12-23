using SidFpNet10Player.App;
using SidFpNet10Player.Tui;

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
    Console.Error.WriteLine("SidFpNet10Player is an interactive terminal player and needs a real console.");
    Console.Error.WriteLine("Run it directly instead of redirecting stdin or stdout.");
    return 2;
}

// Restore the terminal on Ctrl+C. Without this the cursor stays hidden and the
// code page stays at 65001 in the shell the user goes back to.
//
// The process ends as soon as the handler returns, without unwinding the main
// thread's using block, and .NET runs no finalizers on the way out, so the native
// player is released here. Its destructor stops the device and cancels a running
// render; a WAV export in progress then deletes its partial file instead of
// leaving one whose header claims the full length. SidPlayer.Dispose is safe from
// any thread, and a native call still running on the main thread holds the handle
// until it returns.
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
    Console.WriteLine("Most common cause: the native sidfpbridge library or libsidplayfp/libresidfp runtime DLLs are not beside the .NET executable.");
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
