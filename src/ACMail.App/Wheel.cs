using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace ACMail.App;

/// <summary>
/// Scrolls by how far the fingers moved on a trackpad. Left to itself, WPF scrolls three rows for every
/// wheel message, and a trackpad sends dozens of small ones where a mouse sends one.
/// </summary>
internal static class Wheel
{
    /// <summary>How far a trackpad scrolls for what would be one click of a mouse wheel. About what a web page does.</summary>
    private const double TrackpadStep = 100;

    // Where a scroll that isn't on screen yet will end, so that quick movements add up.
    private static ScrollViewer? _moving;
    private static double _target;

    public static void Start() => EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.MouseWheelEvent, new MouseWheelEventHandler(OnWheel));

    private static void OnWheel(object sender, MouseWheelEventArgs e)
    {
        var viewer = (ScrollViewer)sender;
        if (e.Handled || viewer.ScrollableHeight <= 0) return;
        var clicks = e.Delta / (double)Mouse.MouseWheelDeltaForOneLine;
        var step = TrackpadStep;
        if (clicks == Math.Truncate(clicks))
        {
            // A mouse. Only lists that scroll by the pixel need help to go on moving by rows.
            if (viewer.TemplatedParent is not ListBox { Items.Count: > 0 } list || VirtualizingPanel.GetScrollUnit(list) != ScrollUnit.Pixel) return;
            var rows = SystemParameters.WheelScrollLines;
            step = rows < 0 ? viewer.ViewportHeight : rows * viewer.ExtentHeight / list.Items.Count;
        }
        if (_moving != viewer)
        {
            (_moving, _target) = (viewer, viewer.VerticalOffset);
            viewer.Dispatcher.InvokeAsync(() => _moving = null, DispatcherPriority.Loaded);
        }
        _target = Math.Clamp(_target - clicks * step, 0, viewer.ScrollableHeight);
        viewer.ScrollToVerticalOffset(_target);
        e.Handled = true;
    }
}
