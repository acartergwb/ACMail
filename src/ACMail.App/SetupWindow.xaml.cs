using System.ComponentModel;
using System.IO;
using System.Windows;
using ACMail.Core;

namespace ACMail.App;

public partial class SetupWindow : Window
{
    private readonly DataFolder _data;
    private readonly Account? _previous;

    public SetupWindow(DataFolder data, Account? previous, string? problem)
    {
        InitializeComponent();
        _data = data;
        _previous = previous;
        if (previous != null) { Server.Text = previous.Server; User.Text = previous.User; }
        if (problem != null) Say(problem);
        Loaded += (_, _) => { if (previous != null) Password.Focus(); else { Server.Focus(); Server.CaretIndex = Server.Text.Length; } };
    }

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        var address = Server.Text.Trim();
        if (!address.Contains("://")) address = "https://" + address;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var server) || server.Host == "" || !DominoClient.IsAllowed(server))
        {
            Say("Enter the server address, starting with https.");
            Server.Focus();
            return;
        }
        if (User.Text.Trim() == "" || Password.Password == "") { Say("Enter your Domino user name and internet password."); return; }

        Problem.Visibility = Visibility.Collapsed;
        Connect.IsEnabled = false;
        Connect.Content = "Connecting";
        var domino = new DominoClient(server, User.Text.Trim(), Password.Password);
        try
        {
            var email = await domino.SignInAsync();
            var account = new Account(server.GetLeftPart(UriPartial.Authority), User.Text.Trim(), email);
            // Someone else's mail must not stay behind.
            if (_previous != null && (_previous.Server, _previous.User) != (account.Server, account.User)) _data.SignOut(_previous);
            PasswordStore.Save(account, Password.Password);
            _data.SaveAccount(account);
            ((App)Application.Current).ShowMail(account, domino);
            return;
        }
        catch (DominoException problem)
        {
            Say(problem.Message);
            if (problem.Problem == DominoProblem.WrongPassword) { Password.Clear(); Password.Focus(); }
        }
        catch (Exception problem) when (problem is Win32Exception or IOException or UnauthorizedAccessException) { Say("Windows could not save your sign-in. " + problem.Message); }
        domino.Dispose();
        Connect.IsEnabled = true;
        Connect.Content = "Connect";
    }

    private void Say(string problem)
    {
        Problem.Text = problem;
        Problem.Visibility = Visibility.Visible;
    }
}
