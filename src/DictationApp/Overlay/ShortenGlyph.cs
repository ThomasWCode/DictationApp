using System.Windows;
using System.Windows.Media;

namespace DictationApp.Overlay;

/// <summary>
/// The phone's shorten button (→|, an arrow into a bar) on a dark circle, shown beside the level bars while letting go
/// would finish the dictation shortened (Tab pressed while holding the chord). Drawn as <c>ShortenButtonView</c> is.
/// </summary>
public sealed class ShortenGlyph : FrameworkElement
{
    private static readonly Brush Dark = Frozen(new SolidColorBrush(Color.FromArgb(0xF0, 0x16, 0x1A, 0x20)));
    private static readonly Brush Rim = Frozen(new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)));

    protected override void OnRender(DrawingContext dc)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0)
        {
            return;
        }

        var c = new Point(ActualWidth / 2, ActualHeight / 2);
        dc.DrawEllipse(Dark, new Pen(Rim, size * 0.035), c, size / 2, size / 2);

        // An arrow into a bar: finish, shortened.
        var s = size * 0.46;
        var h = s / 2;
        var barX = c.X + h * 0.75;
        var pen = new Pen(Brushes.White, s * 0.18) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.DrawLine(pen, new Point(c.X - h, c.Y), new Point(barX - s * 0.2, c.Y));
        var head = new StreamGeometry();
        using (var g = head.Open())
        {
            g.BeginFigure(new Point(barX - s * 0.45, c.Y - s * 0.3), false, false);
            g.LineTo(new Point(barX - s * 0.12, c.Y), true, true);
            g.LineTo(new Point(barX - s * 0.45, c.Y + s * 0.3), true, true);
        }

        head.Freeze();
        dc.DrawGeometry(null, pen, head);
        dc.DrawLine(pen, new Point(barX, c.Y - h), new Point(barX, c.Y + h));
    }

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}
