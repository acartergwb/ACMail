using System.Windows;
using System.Windows.Controls;

namespace ACMail.App;

/// <summary>Asks for the name of a folder, new or not.</summary>
public partial class FolderNameWindow : Window
{
    private readonly Func<string, Task<string?>> _save;

    /// <param name="save">Makes or renames the folder, and returns what went wrong if it couldn't.</param>
    public FolderNameWindow(Window owner, string heading, string button, string name, Func<string, Task<string?>> save)
    {
        InitializeComponent();
        _save = save;
        (Title, Heading.Text, SaveButton.Content, FolderName.Text) = (heading, heading, button, name);
        this.Cover(owner);
        Loaded += (_, _) => { FolderName.Focus(); FolderName.SelectAll(); };
        Closing += (_, e) => e.Cancel = !CancelButton.IsEnabled;
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        SaveButton.IsEnabled = CancelButton.IsEnabled = FolderName.IsEnabled = false;
        var problem = await _save(FolderName.Text.Trim());
        SaveButton.IsEnabled = CancelButton.IsEnabled = FolderName.IsEnabled = true;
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
