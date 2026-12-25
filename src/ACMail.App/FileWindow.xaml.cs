using System.Windows;

namespace ACMail.App;

public enum FileChoice { Nothing, Open, Download }

/// <summary>Asks what to do with an attachment that can be opened.</summary>
public partial class FileWindow : Window
{
    private FileChoice _choice;

    private FileWindow(Window owner, string name)
    {
        InitializeComponent();
        (Title, FileName.Text, Mark.File) = (name, name, name);
        this.Cover(owner);
        Loaded += (_, _) => OpenButton.Focus();
    }

    public static FileChoice Ask(Window owner, string name)
    {
        var window = new FileWindow(owner, name);
        window.ShowDialog();
        return window._choice;
    }

    private void OnOpen(object sender, RoutedEventArgs e) => Choose(FileChoice.Open);
    private void OnDownload(object sender, RoutedEventArgs e) => Choose(FileChoice.Download);

    private void Choose(FileChoice choice)
    {
        _choice = choice;
        DialogResult = true;
    }
}
