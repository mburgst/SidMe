using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using SidMe.App;

namespace SidMe.Gui;

internal sealed partial class GuiApp : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            try
            {
                (PlayerSession session, string? status, Exception? error) = Program.Opening.GetAwaiter().GetResult();
                var player = new PlayerViewModel(session, status, error);
                player.UseMediaKeys();
                desktop.MainWindow = new MainWindow(player, Program.Start);
                // Disposing the session stops the device and ends a running render cleanly.
                desktop.Exit += (_, _) =>
                {
                    player.LeaveMediaKeys();
                    session.Dispose();
                };
            }
            catch (Exception ex)
            {
                // Almost always a missing or mismatched audio library, which the
                // message explains. There is no console to print it to.
                desktop.MainWindow = new StartupErrorWindow(ex);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
