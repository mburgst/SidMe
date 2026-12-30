using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace SidMe.Gui;

/// <summary>Why the player could not be created, in a window that can be read and copied from.</summary>
internal sealed class StartupErrorWindow : Window
{
    public StartupErrorWindow(Exception error)
    {
        Title = "SidMe cannot start";
        Width = 640;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Content = new StackPanel
        {
            Margin = new Thickness(24),
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = "SidMe cannot start", FontSize = 20, FontWeight = FontWeight.SemiBold },
                new SelectableTextBlock { Text = error.Message, TextWrapping = TextWrapping.Wrap },
                new TextBlock
                {
                    Text = "The folder \"native\" beside the program must hold the miniaudio device library (sidfpbridge) that belongs to this version.",
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.7,
                },
            },
        };
    }
}
