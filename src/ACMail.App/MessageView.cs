using System.Diagnostics;
using System.IO;
using System.Text;
using ACMail.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace ACMail.App;

/// <summary>
/// Shows one message in a locked-down browser. It has no scripts, saves nothing, and every
/// request it makes is answered here: only the message itself is served, plus pictures over
/// https once the person asks for them. Links open in the normal browser.
/// </summary>
internal sealed class MessageView(WebView2 browser, string folder)
{
    // ".invalid" can never be a real host, so nothing can reach the network by this name.
    private const string Host = "https://message.invalid/";

    private MessagePage? _page;
    private string _address = "";
    private bool _pictures;

    public async Task StartAsync()
    {
        browser.CreationProperties = new CoreWebView2CreationProperties { UserDataFolder = folder, IsInPrivateModeEnabled = true };
        await browser.EnsureCoreWebView2Async();
        var core = browser.CoreWebView2;
        browser.AllowExternalDrop = false; // A file dropped here would open in place of the message.
        core.Settings.IsScriptEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsWebMessageEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnRequest;
        core.NavigationStarting += (_, e) =>
        {
            if (e.Uri == _address) return;
            e.Cancel = true;
            if (e.IsUserInitiated) OpenLink(e.Uri);
        };
        core.NewWindowRequested += (_, e) => { e.Handled = true; if (e.IsUserInitiated) OpenLink(e.Uri); };
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
    }

    public void Show(MessagePage page, bool pictures)
    {
        (_page, _pictures) = (page, pictures);
        _address = Host + Guid.NewGuid().ToString("N");
        browser.CoreWebView2.Navigate(_address);
    }

    private void OnRequest(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var environment = browser.CoreWebView2.Environment;
        if (e.Request.Uri == _address && _page != null)
            e.Response = environment.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(_page.Html)), 200, "OK",
                $"Content-Type: text/html; charset=utf-8\r\nContent-Security-Policy: {_page.Policy}\r\nReferrer-Policy: no-referrer\r\nX-DNS-Prefetch-Control: off\r\nCache-Control: no-store");
        else if (!(_pictures && e.ResourceContext == CoreWebView2WebResourceContext.Image && e.Request.Uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            e.Response = environment.CreateWebResourceResponse(null, 403, "Blocked", "");
    }

    /// <summary>Only web addresses are opened. Anything else in a message could start a program.</summary>
    private static void OpenLink(string address)
    {
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }
}
