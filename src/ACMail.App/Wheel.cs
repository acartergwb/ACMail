using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ACMail.App;

/// <summary>
/// Scrolls the way a web page does. Left to itself, WPF jumps three rows for every wheel message, which is
/// far for a mouse in a list with high rows, and a trackpad sends dozens of small messages where a mouse sends one.
/// </summary>
internal static class Wheel
{
    /// <summary>How far one click of a mouse wheel scrolls, with Windows set to three lines a click as it is at first.</summary>
    private const double Step = 100;
    private const int UsualLines = 3;
    /// <summary>A click of the mouse wheel is nearly there after three times this.</summary>
    private static readonly TimeSpan Glide = TimeSpan.FromMilliseconds(45), GlideAtMost = TimeSpan.FromMilliseconds(500);

    // Where a scroll that isn't on screen yet will end, so that quick movements add up.
    private static ScrollViewer? _moving;
    private static double _target;

    // The same for a mouse, which takes a few frames to get there.
    private static ScrollViewer? _gliding;
    private static double _goal;
    private static TimeSpan _frame, _until;

    public static void Start() => EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.MouseWheelEvent, new MouseWheelEventHandler(OnWheel));

    private static void OnWheel(object sender, MouseWheelEventArgs e)
    {
        var viewer = (ScrollViewer)sender;
        if (e.Handled || viewer.ScrollableHeight <= 0) return;
        var clicks = e.Delta / (double)Mouse.MouseWheelDeltaForOneLine;
        if (clicks == Math.Truncate(clicks))
        {
            // Lists that scroll by the row count in rows, not in pixels.
            if (viewer.CanContentScroll && !(viewer.TemplatedParent is ListBox list && VirtualizingPanel.GetScrollUnit(list) == ScrollUnit.Pixel)) return;
            var lines = SystemParameters.WheelScrollLines;
            GlideBy(viewer, -clicks * (lines < 0 ? viewer.ViewportHeight : Step * lines / UsualLines));
        }
        else
        {
            if (_gliding != null) StopGliding();
            if (_moving != viewer)
            {
                (_moving, _target) = (viewer, viewer.VerticalOffset);
                viewer.Dispatcher.InvokeAsync(() => _moving = null, DispatcherPriority.Loaded);
            }
            _target = Math.Clamp(_target - clicks * Step, 0, viewer.ScrollableHeight);
            viewer.ScrollToVerticalOffset(_target);
        }
        e.Handled = true;
    }

    private static void GlideBy(ScrollViewer viewer, double distance)
    {
        if (_gliding != viewer)
        {
            StopGliding();
            (_gliding, _goal, _frame) = (viewer, viewer.VerticalOffset, TimeSpan.Zero);
            CompositionTarget.Rendering += OnFrame;
        }
        _goal = Math.Clamp(_goal + distance, 0, viewer.ScrollableHeight);
        _until = TimeSpan.Zero;
        // Someone who turned animations off in Windows gets there at once.
        if (!SystemParameters.ClientAreaAnimation) Arrive();
    }

    private static void OnFrame(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (_gliding is not { } viewer || now == _frame) return;
        var passed = _frame == TimeSpan.Zero ? TimeSpan.FromMilliseconds(16) : now - _frame;
        _frame = now;
        if (_until == TimeSpan.Zero) _until = now + GlideAtMost;
        var left = _goal - viewer.VerticalOffset;
        if (Math.Abs(left) < 1 || now >= _until) Arrive();
        else viewer.ScrollToVerticalOffset(viewer.VerticalOffset + left * (1 - Math.Exp(-passed / Glide)));
    }

    private static void Arrive()
    {
        _gliding?.ScrollToVerticalOffset(_goal);
        StopGliding();
    }

    private static void StopGliding()
    {
        CompositionTarget.Rendering -= OnFrame;
        _gliding = null;
    }
}
