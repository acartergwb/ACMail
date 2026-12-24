using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ACMail.App;

/// <summary>The sidebar as a menu over the mail, for windows too narrow to keep it on show. It borrows the real sidebar and gives it back when it closes.</summary>
internal sealed class FolderMenu : Window
{
    private const double PanelWidth = 264;
    private readonly Border _panel;
    private bool _closing;

    public FolderMenu(Window owner, FrameworkElement sidebar)
    {
        (Title, WindowStyle, AllowsTransparency, ResizeMode, ShowInTaskbar, ThemeMode, FontSize) = ("Folders", WindowStyle.None, true, ResizeMode.NoResize, false, ThemeMode.None, owner.FontSize);
        SetResourceReference(BackgroundProperty, "Shade");
        SetResourceReference(ForegroundProperty, "Text");
        AutomationProperties.SetName(this, "Folders");
        _panel = new Border { Width = PanelWidth, HorizontalAlignment = HorizontalAlignment.Left, BorderThickness = new Thickness(0, 1, 1, 0), CornerRadius = new CornerRadius(0, 10, 0, 0), Child = sidebar, RenderTransform = new TranslateTransform() };
        _panel.SetResourceReference(Border.BackgroundProperty, "Back");
        _panel.SetResourceReference(Border.BorderBrushProperty, "Line");
        Content = _panel;
        // The main window's own keys, such as F5, go on working.
        CommandBindings.AddRange(owner.CommandBindings);
        InputBindings.AddRange(owner.InputBindings);
        this.Cover(owner);
        MouseDown += (_, e) => { if (!_panel.IsMouseOver) { e.Handled = true; Close(); } };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        Deactivated += (_, _) => { if (!_closing) Close(); };
        Closing += (_, _) => { _closing = true; _panel.Child = null; };
        Loaded += (_, _) =>
        {
            if (SystemParameters.ClientAreaAnimation) _panel.RenderTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-PanelWidth, 0, TimeSpan.FromMilliseconds(140)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
        };
    }
}
