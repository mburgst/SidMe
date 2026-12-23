using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using SidMe.Model;

namespace SidMe.Gui;

/// <summary>
/// The C64's 64 KB as a strip: the tune's data as a block, init and play as markers above it,
/// addresses below it.
/// </summary>
internal sealed class MemoryBar : Control
{
    public static readonly StyledProperty<MemoryMap?> MapProperty =
        AvaloniaProperty.Register<MemoryBar, MemoryMap?>(nameof(Map));

    private const double StripTop = 13;
    private const double StripHeight = 14;
    private const double AxisTop = StripTop + StripHeight + 1;
    private const double TotalHeight = 40;
    private const double MinBlock = 3; // a few bytes would otherwise be thinner than a pixel
    private const double FontSize = 10;
    private const double MarkerGap = 6;

    private static readonly IBrush Ram = Brush("#241805");
    private static readonly IBrush Line = Brush("#4A340E");
    private static readonly IBrush Accent = Brush("#FFB000");
    private static readonly IBrush LightAccent = Brush("#FFD98A");
    private static readonly IBrush Soft = Brush("#C99A45");
    private static readonly IBrush Panel = Brush("#1A1104");

    private static readonly IPen Outline = new Pen(Line).ToImmutable();

    static MemoryBar() => AffectsRender<MemoryBar>(MapProperty, TextElement.FontFamilyProperty);

    public MemoryMap? Map
    {
        get => GetValue(MapProperty);
        set => SetValue(MapProperty, value);
    }

    public static string Tip(MemoryMap? map) => map is null
        ? "Shows where a tune's data is loaded in the C64's 64 KB of memory."
        : $"The amber block is where the tune's data is loaded in the C64's 64 KB of memory ({map.Range()}); "
            + "memory it uses elsewhere while playing is not known.";

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsFinite(availableSize.Width) ? availableSize.Width : 670, TotalHeight);

    public override void Render(DrawingContext context)
    {
        double width = Bounds.Width;
        if (width < 1)
            return;

        // Only painted pixels react to the mouse; this keeps the tooltip alive between them.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        var strip = new Rect(0, StripTop, width, StripHeight);
        using (context.PushClip(new RoundedRect(strip, 3)))
        {
            context.FillRectangle(Ram, strip);
            // The empty part is close to the panel colour; the outline shows how far it goes.
            context.DrawRectangle(null, Outline, strip.Deflate(0.5), 3, 3);
            foreach (var (start, end, _) in MemoryMap.Overlays)
                context.FillRectangle(Line, Span(start, end, width));
            // Neighbouring areas have the same colour, so a gap marks the border.
            foreach (var (start, _, _) in MemoryMap.Overlays)
                context.FillRectangle(Panel, new Rect(X(start, width), StripTop, 1, StripHeight));
            DrawOverlayNames(context, width, Soft);

            if (Map is { } map)
            {
                Rect block = Block(map, width);
                context.FillRectangle(Accent, block);
                // Again in dark, but only on the block, so a half covered name stays readable.
                using (context.PushClip(block))
                    DrawOverlayNames(context, width, Panel);
            }
        }

        DrawAxis(context, width);
        if (Map is not null)
            DrawMarkers(context, Map, width);
    }

    private void DrawOverlayNames(DrawingContext context, double width, IBrush brush)
    {
        foreach (var (start, end, name) in MemoryMap.Overlays)
        {
            Rect area = Span(start, end, width);
            FormattedText text = Text(name, brush);
            if (text.Width + 4 <= area.Width)
                context.DrawText(text, new Point(area.Center.X - text.Width / 2, area.Center.Y - text.Height / 2));
        }
    }

    private void DrawAxis(DrawingContext context, double width)
    {
        FormattedText last = Text("$FFFF", Soft);
        double lastX = width - last.Width;
        if (lastX < 0)
            return;
        context.DrawText(last, new Point(lastX, AxisTop));

        int step = 0x1000;
        while (step < MemoryMap.Size && width * step / MemoryMap.Size < last.Width + 14)
            step *= 2;

        for (int address = 0; address < MemoryMap.Size; address += step)
        {
            FormattedText text = Text("$" + address.ToString("X4", CultureInfo.InvariantCulture), Soft);
            double x = address == 0 ? 0 : X(address, width) - text.Width / 2;
            if (x + text.Width + 6 <= lastX)
                context.DrawText(text, new Point(x, AxisTop));
        }
    }

    private void DrawMarkers(DrawingContext context, MemoryMap map, double width)
    {
        var markers = new List<(double X, FormattedText Text)>();
        if (map.Init != 0)
            markers.Add((MarkerX(map.Init, width), Text("init", LightAccent)));
        if (map.Play != 0)
            markers.Add((MarkerX(map.Play, width), Text("play", Accent)));
        if (markers.Count == 0)
            return;

        // Init and play are usually a few bytes apart, on the same pixel. The names therefore
        // point away from each other: left one to the left, right one to the right.
        markers.Sort((a, b) => a.X.CompareTo(b.X));
        var (leftX, leftText) = markers[0];
        var (rightX, rightText) = markers[^1];
        double left = leftX - MarkerGap - leftText.Width;
        double right = rightX + MarkerGap;

        if (markers.Count == 1)
        {
            left = right + rightText.Width <= width ? right : left;
        }
        else if (left < 0)
        {
            // No room at the left edge: beside its own marker, or in front of the other name.
            left = leftX + MarkerGap;
            if (left + leftText.Width + MarkerGap > rightX)
            {
                left = right;
                right = left + leftText.Width + MarkerGap;
            }
        }

        // Checked separately: one marker can sit at each end of the strip.
        if (markers.Count == 2 && right + rightText.Width > width)
        {
            right = rightX - MarkerGap - rightText.Width;
            if (right - MarkerGap < leftX)
            {
                right = left + leftText.Width - rightText.Width;
                left = right - MarkerGap - leftText.Width;
            }
        }

        context.DrawText(leftText, new Point(left, 0));
        if (markers.Count > 1)
            context.DrawText(rightText, new Point(right, 0));
        foreach (var (x, _) in markers)
            context.DrawGeometry(LightAccent, null, Pointer(x));
    }

    private static StreamGeometry Pointer(double x)
    {
        var geometry = new StreamGeometry();
        using StreamGeometryContext g = geometry.Open();
        g.BeginFigure(new Point(x - 4, StripTop - 6), isFilled: true);
        g.LineTo(new Point(x + 4, StripTop - 6));
        g.LineTo(new Point(x, StripTop - 1));
        g.EndFigure(isClosed: true);
        return geometry;
    }

    private static Rect Block(MemoryMap map, double width)
    {
        Rect span = Span(map.Start, map.End, width);
        double blockWidth = Math.Max(span.Width, MinBlock);
        return new Rect(Math.Max(0, Math.Min(span.X, width - blockWidth)), StripTop, blockWidth, StripHeight);
    }

    private static Rect Span(int start, int end, double width)
    {
        double x = X(start, width);
        return new Rect(x, StripTop, Math.Max(0, X(end + 1, width) - x), StripHeight);
    }

    // Whole pixels keep the edges sharp.
    private static double X(int address, double width) => Math.Round(address * width / MemoryMap.Size);

    // The whole pointer stays inside at the ends of the strip.
    private static double MarkerX(int address, double width) =>
        Math.Max(4, Math.Min(X(address, width) + 1, width - 4));

    private FormattedText Text(string text, IBrush brush) => new(text, CultureInfo.InvariantCulture,
        FlowDirection.LeftToRight, new Typeface(TextElement.GetFontFamily(this)), FontSize, brush);

    private static IBrush Brush(string color) => new SolidColorBrush(Color.Parse(color)).ToImmutable();
}
