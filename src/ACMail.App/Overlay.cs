using System.Windows;

namespace ACMail.App;

/// <summary>Lays a window over the one it belongs to, as a shade with something in the middle. The browser that shows messages draws over anything inside the main window.</summary>
internal static class Overlay
{
    public static void Cover(this Window window, Window owner)
    {
        window.Owner = owner;
        // Not over the title bar.
        var inside = (owner as MainWindow)?.Whole ?? (FrameworkElement)owner.Content;
        var corner = PresentationSource.FromVisual(owner)!.CompositionTarget.TransformFromDevice.Transform(inside.PointToScreen(new Point()));
        (window.Left, window.Top, window.Width, window.Height) = (corner.X, corner.Y, inside.ActualWidth, inside.ActualHeight);
    }
}
