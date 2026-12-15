using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace BloatwareScan;

// One measure over time, for one app. Point at it to read the value at any moment.
public sealed class LineChart : FrameworkElement
{
    private static readonly Brush Teal = Frozen(0x2D, 0xD4, 0xBF), Soft = Frozen(0xA3, 0xAD, 0xBA), Ink = Frozen(0xF0, 0xF2, 0xF5), Back = Frozen(0x1A, 0x22, 0x2D), Rule = Frozen(0x2F, 0x3A, 0x47);
    private const double Top = 20, Bottom = 20;
    private (double At, double Value)[] _points = [];
    private double _from, _to = 1, _max = 1;
    private Func<double, string> _text = v => v.ToString(CultureInfo.CurrentCulture);
    private string _maxText = "";
    private double? _mouse;

    public void Show((double At, double Value)[] points, double from, double to, double max, string maxText, Func<double, string> text)
    {
        (_points, _from, _to, _max, _maxText, _text) = (points, from, Math.Max(to, from + 1), max, maxText, text);
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e) { _mouse = e.GetPosition(this).X; InvalidateVisual(); }
    protected override void OnMouseLeave(MouseEventArgs e) { _mouse = null; InvalidateVisual(); }

    protected override void OnRender(DrawingContext d)
    {
        double w = ActualWidth, h = ActualHeight, floor = h - Bottom;
        if (w < 20 || h < 50) return;
        d.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h)); // So the whole chart answers the mouse.
        double X(double at) => (at - _from) / (_to - _from) * (w - 5);
        double Y(double v) => floor - Math.Clamp(v / _max, 0, 1) * (floor - Top);
        d.DrawLine(new Pen(Rule, 1), new Point(0, Top), new Point(w, Top));
        d.DrawLine(new Pen(Rule, 1), new Point(0, floor), new Point(w, floor));

        if (_points.Length > 1)
        {
            var line = new StreamGeometry();
            using (var g = line.Open())
            {
                g.BeginFigure(new Point(X(_points[0].At), Y(_points[0].Value)), false, false);
                g.PolyLineTo(_points.Skip(1).Select(p => new Point(X(p.At), Y(p.Value))).ToList(), true, true);
            }
            d.DrawGeometry(null, new Pen(Teal, 2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, line);
        }
        if (_mouse is { } x && _points.Length > 0)
        {
            var near = _points.MinBy(p => Math.Abs(X(p.At) - x));
            var at = new Point(X(near.At), Y(near.Value));
            d.DrawLine(new Pen(Soft, 1), new Point(at.X, Top), new Point(at.X, floor));
            d.DrawEllipse(Teal, new Pen(Back, 2), at, 5, 5);
            Write(d, $"{_text(near.Value)}, {Since(_to - near.At)}", Ink, 0, 0, false);
        }
        else Write(d, _maxText, Soft, 0, 0, false);
        Write(d, Since(_to - _from), Soft, 0, floor + 3, false);
        Write(d, "Now", Soft, w, floor + 3, true);
    }

    private static string Since(double s) => s < 3 ? "now" : s < 90 ? $"{s:0} seconds ago" : $"{s / 60:0} minutes ago";

    private void Write(DrawingContext d, string text, Brush brush, double x, double y, bool right)
    {
        var t = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 12, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        d.DrawText(t, new Point(right ? x - t.Width : x, y));
    }

    private static SolidColorBrush Frozen(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
}
