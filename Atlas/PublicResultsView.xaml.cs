using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Navigation;
using System.Xml;

namespace Atlas;

public partial class PublicResultsView : UserControl, IDisposable
{
    private CancellationTokenSource? active;
    private (HttpClient Client, Uri Feed)? lastSearch;

    public PublicResultsView() => InitializeComponent();

    internal async Task LoadResultsAsync(HttpClient client, Uri feed)
    {
        active?.Cancel();
        lastSearch = (client, feed);
        using var cancellation = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        active = cancellation;
        Results.ItemsSource = null;
        ShowMessage("Finding public results…");
        try
        {
            var page = await PublicSearch.FetchAsync(client, feed, deadline.Token);
            if (active != cancellation) return;
            SourceCredit.ToolTip = page.Copyright;
            if (page.Results.Count == 0)
            {
                ShowMessage("No public results found.");
                return;
            }
            Results.ItemsSource = page.Results;
            Results.Visibility = Visibility.Visible;
            Results.ScrollIntoView(page.Results[0]);
            Notice.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or XmlException or OperationCanceledException)
        {
            Debug.WriteLine(ex);
            if (active == cancellation) ShowMessage("Public results are unavailable. Try again in a moment.", retry: true);
        }
        finally
        {
            if (active == cancellation) active = null;
        }
    }

    private void ShowMessage(string text, bool retry = false)
    {
        Results.Visibility = Visibility.Collapsed;
        Message.Text = text;
        Retry.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        Notice.Visibility = Visibility.Visible;
        if (UIElementAutomationPeer.FromElement(Message) is { } peer)
            peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private async void RetryClick(object sender, RoutedEventArgs e)
    {
        if (lastSearch is { } search) await LoadResultsAsync(search.Client, search.Feed);
    }

    private void OpenResult(object sender, RequestNavigateEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Win32Exception)
        {
            SourceCredit.Text = "Atlas could not open your default browser.";
            if (UIElementAutomationPeer.FromElement(SourceCredit) is { } peer)
                peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    internal void ClearResults()
    {
        if (lastSearch is null) return;
        Dispose();
        Results.ItemsSource = null;
        ShowMessage("Enter a name, username or email above.");
    }

    public void Dispose()
    {
        active?.Cancel();
        active = null;
        lastSearch = null;
    }
}
