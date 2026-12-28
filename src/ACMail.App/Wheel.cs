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
    private static bool _due;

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
            // Another list: the last one goes where it was going first.
            if (_due) Move();
            (_moving, _target) = (viewer, viewer.VerticalOffset);
        }
        _target = Math.Clamp(_target - clicks * step, 0, viewer.ScrollableHeight);
        if (!_due)
        {
            _due = true;
            viewer.Dispatcher.InvokeAsync(Move, DispatcherPriority.Input);
        }
        e.Handled = true;
    }

    /// <summary>
    /// Scrolls by all that has come in, after the last of it: input that is waiting goes before this. A list takes longer
    /// to lay out than a trackpad takes to send its next message. Laid out for each one, they would pile up, and a turn
    /// the other way would wait behind them for seconds.
    /// </summary>
    private static void Move()
    {
        if (!_due) return;
        _due = false;
        if (_moving is not { } viewer) return;
        viewer.ScrollToVerticalOffset(_target);
        // Once it is there, the next movement starts from where the list is. It may have been scrolled another way since.
        viewer.Dispatcher.InvokeAsync(() => { if (!_due) _moving = null; }, DispatcherPriority.Loaded);
    }
}
