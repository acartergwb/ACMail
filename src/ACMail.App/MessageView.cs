using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Threading;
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
    private bool _pictures, _painting;
    private ulong _navigation;
    private readonly DispatcherTimer _late = new() { Interval = PaintedBy };
    /// <summary>A page that never says it was painted counts as painted this long after it was read.</summary>
    private static readonly TimeSpan PaintedBy = TimeSpan.FromMilliseconds(300);

    /// <summary>The page last asked for is on show. Until then, the browser goes on showing the one before it.</summary>
    public event Action? Painted;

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
            if (e.Uri == _address) { _navigation = e.NavigationId; return; }
            e.Cancel = true;
            if (e.IsUserInitiated) OpenLink(e.Uri);
        };
        core.NewWindowRequested += (_, e) => { e.Handled = true; if (e.IsUserInitiated) OpenLink(e.Uri); };
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.ContentLoading += (_, e) => _painting = e.NavigationId == _navigation;
        core.DOMContentLoaded += (_, e) => { if (_painting && e.NavigationId == _navigation) { _late.Stop(); _late.Start(); } };
        _late.Tick += (_, _) => TellPainted();
        // The browser has no event for this of its own.
        core.GetDevToolsProtocolEventReceiver("Page.lifecycleEvent").DevToolsProtocolEventReceived += (_, e) =>
        {
            // From here on the browser has the new page, so this can't be about the old one.
            if (_painting && e.ParameterObjectAsJson.Contains("\"firstPaint\"", StringComparison.Ordinal)) TellPainted();
        };
        await core.CallDevToolsProtocolMethodAsync("Page.enable", "{}");
        await core.CallDevToolsProtocolMethodAsync("Page.setLifecycleEventsEnabled", "{\"enabled\":true}");
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        // The process that draws messages takes seconds to start. An empty page starts it before the first message is opened.
        Show(new("", "default-src 'none'", false), false);
    }

    /// <summary>What was asked for is not wanted any more, so nothing is said about it when it is painted.</summary>
    public void Forget()
    {
        _late.Stop();
        (_address, _navigation, _painting) = ("", 0, false);
    }

    private void TellPainted()
    {
        _late.Stop();
        _painting = false;
        Painted?.Invoke();
    }

    public void Show(MessagePage page, bool pictures)
    {
        Forget();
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
