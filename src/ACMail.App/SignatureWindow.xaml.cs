using System.Windows;

namespace ACMail.App;

public partial class SignatureWindow : Window
{
    public SignatureWindow(string signature)
    {
        InitializeComponent();
        SignatureText.Text = signature;
        Loaded += (_, _) => SignatureText.Focus();
    }

    public string Signature => SignatureText.Text.Replace("\r\n", "\n").Trim();

    private void OnSave(object sender, RoutedEventArgs e) => DialogResult = true;
}
