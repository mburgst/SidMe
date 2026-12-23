using Avalonia;
using SidMe.App;

namespace SidMe.Gui;

internal static class Program
{
    /// <summary>What the command line asked for, run once the window is up.</summary>
    internal static StartRequest Start { get; private set; } = new StartRequest.Resume();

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

        LinuxFonts.BindHarfBuzz();
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<GuiApp>().UsePlatformDetect().WithInterFont().LogToTrace();
}
