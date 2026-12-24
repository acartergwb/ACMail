using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace ACMail.App;

/// <summary>A line icon in the color of the text around it.</summary>
public sealed class Icon : FrameworkElement
{
    private const double Grid = 24, Line = 1.7;

    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(nameof(Data), typeof(Geometry), typeof(Icon), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty FilledProperty = DependencyProperty.Register(nameof(Filled), typeof(bool), typeof(Icon), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(typeof(Icon), new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    public Icon() => (Width, Height, VerticalAlignment) = (18, 18, VerticalAlignment.Center);

    public Geometry? Data { get => (Geometry?)GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public bool Filled { get => (bool)GetValue(FilledProperty); set => SetValue(FilledProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    protected override void OnRender(DrawingContext drawing)
    {
        if (Data == null) return;
        var pen = new Pen(Foreground, Line) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        drawing.PushTransform(new ScaleTransform(ActualWidth / Grid, ActualHeight / Grid));
        drawing.DrawGeometry(Filled ? Foreground : null, pen, Data);
        drawing.Pop();
    }
}
