using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using SidMe.Model;

namespace SidMe.Gui;

/// <summary>The C64's 64 KB as a bar, with the loaded tune's range and its init and play addresses in it.</summary>
internal sealed class MemoryBar : Control
{
    public static readonly StyledProperty<MemoryMap?> MapProperty = AvaloniaProperty.Register<MemoryBar, MemoryMap?>(nameof(Map));

    private const double BarHeight = 20;
    private static readonly IBrush Back = new SolidColorBrush(Color.Parse("#2A264C"));
    private static readonly IBrush Zone = new SolidColorBrush(Color.Parse("#403A70"));
    private static readonly IBrush Tune = new SolidColorBrush(Color.Parse("#8F80EE"));
    private static readonly IBrush Soft = new SolidColorBrush(Color.Parse("#A9A3CF"));
    private static readonly IPen Mark = new Pen(Brushes.White, 1.5);

    static MemoryBar() => AffectsRender<MemoryBar>(MapProperty);

    public MemoryMap? Map { get => GetValue(MapProperty); set => SetValue(MapProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(0, BarHeight + 16);

    public override void Render(DrawingContext context)
    {
        double width = Bounds.Width;
        double X(int address) => address * width / MemoryMap.Size;

        context.FillRectangle(Back, new Rect(0, 0, width, BarHeight), 3);
        foreach (MemoryZone zone in MemoryMap.Zones)
            context.FillRectangle(Zone, new Rect(X(zone.Start), 0, X(zone.End + 1) - X(zone.Start), BarHeight));

        if (Map is MemoryMap map)
        {
            // A tune of a few bytes still shows.
            context.FillRectangle(Tune, new Rect(X(map.Start), 0, Math.Max(3, X(map.End + 1) - X(map.Start)), BarHeight));
            foreach (int address in new[] { map.Init, map.Play })
            {
                if (address != 0)
                    context.DrawLine(Mark, new Point(X(address), 0), new Point(X(address), BarHeight));
            }
        }

        foreach (MemoryZone zone in MemoryMap.Zones.Where(zone => zone.Start >= 0xA000))
        {
            FormattedText name = Text(zone.Name, Brushes.White);
            context.DrawText(name, new Point(X(zone.Start) + 4, (BarHeight - name.Height) / 2));
        }
        for (int address = 0; address < MemoryMap.Size; address += 0x2000)
            context.DrawText(Text($"${address:X4}", Soft), new Point(X(address), BarHeight + 2));
    }

    private static FormattedText Text(string text, IBrush brush) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, brush);
}
