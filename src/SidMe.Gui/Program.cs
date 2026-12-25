using Avalonia;
using SidMe.App;

namespace SidMe.Gui;

internal static class Program
{
    /// <summary>What the command line asked for, run once the window is up.</summary>
    internal static StartRequest Start { get; private set; } = new StartRequest.Resume();

    /// <summary>
    /// The settings and the player. Opening the sound device takes as long as Avalonia
    /// takes to set up its drawing, so the two run side by side.
    /// </summary>
    internal static Task<(PlayerSession Session, string? Status, Exception? Error)> Opening { get; private set; } = null!;

    [STAThread]
    public static int Main(string[] args)
    {
        Start = StartupArgs.Parse(args, Environment.CurrentDirectory);
        if (Start is StartRequest.ShowUsage usage)
        {
            // Windows gives a windowed program no console, but does pass on a redirection.
            (usage.Problem is null ? Console.Out : Console.Error).WriteLine(
                usage.Problem is null ? StartupArgs.Usage : usage.Problem + Environment.NewLine + StartupArgs.Usage);
            return usage.Problem is null ? 0 : 3;
        }

        Opening = Task.Run(Startup.Open);
        LinuxFonts.BindHarfBuzz();
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<GuiApp>().UsePlatformDetect().WithInterFont().LogToTrace();
}
