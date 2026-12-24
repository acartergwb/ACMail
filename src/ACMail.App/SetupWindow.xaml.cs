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
        if (previous != null)
        {
            Heading.Text = "Sign in to your mail";
            Server.Text = previous.Server;
            ServerName.Text = Uri.TryCreate(previous.Server, UriKind.Absolute, out var known) ? known.Host : previous.Server;
            User.Text = previous.User;
            KnownServer.Visibility = Visibility.Visible;
            AskServer.Visibility = Visibility.Collapsed;
        }
        if (problem != null) Say(problem);
        Loaded += (_, _) => { if (previous == null) FocusServer(); else if (previous.User == "") User.Focus(); else Password.Focus(); };
    }

    private void OnChangeServer(object sender, RoutedEventArgs e)
    {
        KnownServer.Visibility = Visibility.Collapsed;
        AskServer.Visibility = Visibility.Visible;
        FocusServer();
    }

    private void FocusServer()
    {
        Server.Focus();
        Server.CaretIndex = Server.Text.Length;
    }

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        var address = Server.Text.Trim();
        if (!address.Contains("://")) address = "https://" + address;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var server) || server.Host == "" || !DominoClient.IsAllowed(server))
        {
            Say("Enter the server address, starting with https.");
            OnChangeServer(sender, e);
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
