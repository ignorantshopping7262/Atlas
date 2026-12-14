using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;

namespace Atlas;

public partial class GoogleResultsView : UserControl, IDisposable
{
    private Task? initialization;
    private Uri? activeAddress;
    private ulong? navigationId;
    private int request;
    private bool disposed;
    internal event Action<Uri>? OpenInBrowserRequested;

    public GoogleResultsView() => InitializeComponent();

    internal async Task LoadResultsAsync(Uri address, string dataFolder)
    {
        if (disposed) return;
        Stop();
        var current = request;
        activeAddress = address;
        ShowMessage("Loading Google results…");
        try
        {
            await (initialization ??= InitializeBrowser(Path.Combine(dataFolder, "WebView")));
            if (disposed || current != request) return;
            var browser = Page.CoreWebView2 ?? throw new InvalidOperationException("The embedded browser did not initialize.");
            browser.Navigate(address.AbsoluteUri);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            initialization = null;
            if (!disposed && current == request)
                ShowMessage("This PC needs Microsoft Edge WebView2 to display Google results inside Atlas.", allowExternal: true);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            initialization = null;
            Debug.WriteLine(ex);
            if (!disposed && current == request)
                ShowMessage("Atlas could not open Google results inside the app.", allowExternal: true);
        }
    }

    private async Task InitializeBrowser(string folder)
    {
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: folder);
        if (disposed) return;
        var options = environment.CreateCoreWebView2ControllerOptions();
        options.IsInPrivateModeEnabled = true;
        await Page.EnsureCoreWebView2Async(environment, options);
        if (disposed) return;
        var browser = Page.CoreWebView2;
        browser.Settings.AreHostObjectsAllowed = false;
        browser.Settings.IsWebMessageEnabled = false;
        browser.Settings.IsGeneralAutofillEnabled = false;
        browser.Settings.IsPasswordAutosaveEnabled = false;
        browser.Settings.AreDevToolsEnabled = false;
        browser.PermissionRequested += (_, e) => { e.State = CoreWebView2PermissionState.Deny; e.SavesInProfile = false; };
        browser.DownloadStarting += (_, e) => { e.Cancel = true; e.Handled = true; };
        browser.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        browser.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (PublicSearch.TryResultAddress(e.Uri, out var address)) browser.Navigate(address.AbsoluteUri);
        };
        browser.NavigationStarting += (sender, e) =>
        {
            if (activeAddress is null || !PublicSearch.TryResultAddress(e.Uri, out _))
            {
                e.Cancel = true;
                return;
            }
            navigationId = e.NavigationId;
        };
        browser.NavigationCompleted += (_, e) =>
        {
            if (activeAddress is null || navigationId != e.NavigationId) return;
            if (e.IsSuccess || e.HttpStatusCode >= 400)
            {
                Page.Visibility = Visibility.Visible;
                Notice.Visibility = Visibility.Collapsed;
            }
            else if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                ShowMessage("Google results could not be reached.", allowExternal: true);
        };
        browser.ProcessFailed += (_, _) =>
        {
            if (activeAddress is not null) ShowMessage("The embedded results stopped responding.", allowExternal: true);
        };
    }

    internal void Stop()
    {
        request++;
        activeAddress = null;
        navigationId = null;
        Page.CoreWebView2?.Stop();
    }

    private void ShowMessage(string text, bool allowExternal = false)
    {
        Page.Visibility = Visibility.Hidden;
        Notice.Visibility = Visibility.Visible;
        Message.Text = text;
        External.Visibility = allowExternal ? Visibility.Visible : Visibility.Collapsed;
        if (UIElementAutomationPeer.FromElement(Message) is { } peer)
            peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void OpenExternal(object sender, RoutedEventArgs e)
    {
        if (activeAddress is { } address) OpenInBrowserRequested?.Invoke(address);
    }

    public void Dispose()
    {
        disposed = true;
        activeAddress = null;
        Page.Dispose();
    }
}
