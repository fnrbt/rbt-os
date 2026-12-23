using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace AvaloniaRbtDemo;

/// <summary>
/// Custom <see cref="Control"/> rendering crisp Skia gradients, cubic bezier curves,
/// geometric primitives, and an interactive pointer highlight ring.
/// </summary>
public sealed class VectorCanvasControl : Control
{
    private Point _pointerPos = new(420, 190);
    private bool _pointerInside;

    public VectorCanvasControl()
    {
        ClipToBounds = true;
    }

    public Point PointerPosition => _pointerPos;

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _pointerPos = e.GetPosition(this);
        _pointerInside = true;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _pointerInside = false;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = Bounds;
        var w = Math.Max(100, bounds.Width);
        var h = Math.Max(100, bounds.Height);

        // Background gradient card
        var bgBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(Color.FromRgb(18, 28, 48), 0.0),
                new GradientStop(Color.FromRgb(29, 53, 87), 0.55),
                new GradientStop(Color.FromRgb(14, 116, 144), 1.0)
            }
        };
        context.DrawRectangle(bgBrush, null, new Rect(0, 0, w, h), 12, 12);

        // Subtle grid
        var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(32, 255, 255, 255)), 1);
        for (double x = 40; x < w; x += 40)
            context.DrawLine(gridPen, new Point(x, 0), new Point(x, h));
        for (double y = 40; y < h; y += 40)
            context.DrawLine(gridPen, new Point(0, y), new Point(w, y));

        // Geometric shapes: rounded accent bar, diamond polygon, radial sphere
        var accentBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(Color.FromRgb(56, 189, 248), 0.0),
                new GradientStop(Color.FromRgb(129, 140, 248), 1.0)
            }
        };
        context.DrawRectangle(accentBrush, null, new Rect(32, 28, Math.Min(260, w - 64), 14), 7, 7);

        var radialBrush = new RadialGradientBrush
        {
            Center = new RelativePoint(0.35, 0.35, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.35, 0.35, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.7, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.7, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(Color.FromRgb(253, 224, 71), 0.0),
                new GradientStop(Color.FromRgb(249, 115, 22), 0.55),
                new GradientStop(Color.FromRgb(220, 38, 38), 1.0)
            }
        };
        context.DrawEllipse(radialBrush, new Pen(Brushes.White, 2), new Point(150, 190), 58, 58);

        // Diamond polygon
        var diamond = new StreamGeometry();
        using (var gc = diamond.Open())
        {
            gc.BeginFigure(new Point(w - 170, 95), true);
            gc.LineTo(new Point(w - 95, 175));
            gc.LineTo(new Point(w - 170, 255));
            gc.LineTo(new Point(w - 245, 175));
            gc.EndFigure(true);
        }
        context.DrawGeometry(
            new SolidColorBrush(Color.FromArgb(190, 52, 211, 153)),
            new Pen(new SolidColorBrush(Color.FromRgb(209, 250, 229)), 2.5),
            diamond);

        // Cubic bezier wave ribbons
        var wave1 = new StreamGeometry();
        using (var gc = wave1.Open())
        {
            gc.BeginFigure(new Point(32, h - 90), false);
            gc.CubicBezierTo(
                new Point(w * 0.28, h - 220),
                new Point(w * 0.58, h + 10),
                new Point(w - 32, h - 130));
            gc.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromRgb(56, 189, 248)), 4.5, lineCap: PenLineCap.Round), wave1);

        var wave2 = new StreamGeometry();
        using (var gc = wave2.Open())
        {
            gc.BeginFigure(new Point(32, h - 60), false);
            gc.CubicBezierTo(
                new Point(w * 0.34, h - 10),
                new Point(w * 0.66, h - 210),
                new Point(w - 32, h - 80));
            gc.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromRgb(244, 114, 182)), 3.5, lineCap: PenLineCap.Round), wave2);

        // Interactive pointer highlight
        var ringColor = _pointerInside ? Color.FromArgb(220, 250, 204, 21) : Color.FromArgb(160, 148, 163, 184);
        context.DrawEllipse(
            new SolidColorBrush(Color.FromArgb(_pointerInside ? (byte)64 : (byte)32, ringColor.R, ringColor.G, ringColor.B)),
            new Pen(new SolidColorBrush(ringColor), 2),
            _pointerPos,
            26,
            26);
        context.DrawEllipse(new SolidColorBrush(ringColor), null, _pointerPos, 5, 5);

        // Crisp label via embedded Liberation Sans (zero Fontconfig)
        var label = new FormattedText(
            _pointerInside
                ? $"Pointer: ({(int)_pointerPos.X}, {(int)_pointerPos.Y})"
                : "Move pointer to highlight (Skia + HarfBuzz, zero Fontconfig)",
            System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface("Liberation Sans", FontStyle.Normal, FontWeight.SemiBold),
            15,
            Brushes.White);
        context.DrawText(label, new Point(32, 54));
    }
}
