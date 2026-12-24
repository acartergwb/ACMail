using System.Windows;
using System.Windows.Controls;

namespace ACMail.App;

public partial class NewFolderWindow : Window
{
    private readonly Func<string, Task<string?>> _create;

    /// <param name="create">Makes the folder, and returns what went wrong if it couldn't.</param>
    public NewFolderWindow(Window owner, Func<string, Task<string?>> create)
    {
        InitializeComponent();
        (Owner, _create) = (owner, create);
        var inside = (FrameworkElement)owner.Content;
        var corner = PresentationSource.FromVisual(owner)!.CompositionTarget.TransformFromDevice.Transform(inside.PointToScreen(new Point()));
        (Left, Top, Width, Height) = (corner.X, corner.Y, inside.ActualWidth, inside.ActualHeight);
        Loaded += (_, _) => FolderName.Focus();
        Closing += (_, e) => e.Cancel = !CancelButton.IsEnabled;
    }

    private async void OnCreate(object sender, RoutedEventArgs e)
    {
        CreateButton.IsEnabled = CancelButton.IsEnabled = FolderName.IsEnabled = false;
        var problem = await _create(FolderName.Text.Trim());
        CreateButton.IsEnabled = CancelButton.IsEnabled = FolderName.IsEnabled = true;
        if (problem == null) { DialogResult = true; return; }
        Say(problem);
        FolderName.Focus();
    }

    private void OnTyped(object sender, TextChangedEventArgs e) { if (Problem != null) Say(""); }

    private void Say(string problem)
    {
        Problem.Text = problem;
        NameEdge.SetResourceReference(Border.BorderBrushProperty, problem == "" ? "Accent" : "Bad");
    }
}
