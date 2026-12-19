using System.Windows;
using System.Windows.Media;

namespace CraftHost.Controls;

/// <summary>Мини-график (sparkline) для карточек мониторинга. Рисуется через StreamGeometry без сторонних библиотек.</summary>
public sealed class Sparkline : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IEnumerable<double>), typeof(Sparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(Sparkline),
        new FrameworkPropertyMetadata(Brushes.MediumSeaGreen, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness), typeof(double), typeof(Sparkline),
        new FrameworkPropertyMetadata(2.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AutoScaleProperty = DependencyProperty.Register(
        nameof(AutoScale), typeof(bool), typeof(Sparkline),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public IEnumerable<double>? Values
    {
        get => (IEnumerable<double>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public Brush Stroke
    {
        get => (Brush)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public bool AutoScale
    {
        get => (bool)GetValue(AutoScaleProperty);
        set => SetValue(AutoScaleProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        List<double> values = Values?.ToList() ?? new List<double>();
        double width = ActualWidth;
        double height = ActualHeight;
        if (values.Count < 2 || width <= 4 || height <= 4) return;

        const double padX = 2;
        const double padY = 4;
        double max = AutoScale ? Math.Max(values.Max(), 1e-6) * 1.2 : 100.0;
        double min = 0;
        double plotWidth = width - padX * 2;
        double plotHeight = height - padY * 2;
        if (plotHeight <= 0) return;

        var line = new StreamGeometry();
        using (StreamGeometryContext ctx = line.Open())
        {
            for (int i = 0; i < values.Count; i++)
            {
                double x = padX + plotWidth * i / (values.Count - 1);
                double normalized = (Math.Clamp(values[i], min, max) - min) / (max - min);
                double y = padY + plotHeight * (1 - normalized);
                if (i == 0) ctx.BeginFigure(new Point(x, y), isFilled: false, isClosed: false);
                else ctx.LineTo(new Point(x, y), isStroked: true, isSmoothJoin: false);
            }
        }
        line.Freeze();

        var fill = new StreamGeometry();
        using (StreamGeometryContext ctx = fill.Open())
        {
            ctx.BeginFigure(new Point(padX, height), isFilled: true, isClosed: true);
            for (int i = 0; i < values.Count; i++)
            {
                double x = padX + plotWidth * i / (values.Count - 1);
                double normalized = (Math.Clamp(values[i], min, max) - min) / (max - min);
                double y = padY + plotHeight * (1 - normalized);
                ctx.LineTo(new Point(x, y), isStroked: false, isSmoothJoin: false);
            }
            ctx.LineTo(new Point(width - padX, height), isStroked: false, isSmoothJoin: false);
        }
        fill.Freeze();

        Color baseColor = Stroke is SolidColorBrush scb ? scb.Color : Colors.MediumSeaGreen;
        var fillBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(90, baseColor.R, baseColor.G, baseColor.B), 0),
                new GradientStop(Color.FromArgb(8, baseColor.R, baseColor.G, baseColor.B), 1)
            }
        };
        fillBrush.Freeze();

        var pen = new Pen(Stroke, StrokeThickness)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();

        drawingContext.DrawGeometry(fillBrush, null, fill);
        drawingContext.DrawGeometry(null, pen, line);
    }
}
