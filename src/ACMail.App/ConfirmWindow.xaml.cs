using System.Windows;

namespace ACMail.App;

/// <summary>Asks before something that covers many messages.</summary>
public partial class ConfirmWindow : Window
{
    private ConfirmWindow(Window owner, string question, string details, string confirm)
    {
        InitializeComponent();
        (Title, Question.Text, Details.Text, ConfirmButton.Content) = (question, question, details, confirm);
        this.Cover(owner);
        Loaded += (_, _) => ConfirmButton.Focus();
    }

    public static bool Ask(Window owner, string question, string details, string confirm) => new ConfirmWindow(owner, question, details, confirm).ShowDialog() == true;

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
