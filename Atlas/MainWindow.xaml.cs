using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Atlas;

public partial class MainWindow : Window
{
    private readonly IReadOnlyList<Site> catalog;
    private readonly HttpClient client;
    private readonly ObservableCollection<Result> results = [];
    private readonly ConcurrentQueue<Result> pending = new();
    private readonly Stopwatch clock = new();
    private readonly Stopwatch motionClock = Stopwatch.StartNew();
    private readonly ProgressMotion motion = new();
    private readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(32) };
    private readonly DispatcherTimer noticeTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer publicSearchTimer = new() { Interval = TimeSpan.FromMilliseconds(650) };
    private readonly Dictionary<PublicResultsView, Uri> requestedResults = new();
    private readonly ICollectionView view;
    private readonly string dataFolder;
    private CancellationTokenSource? active;
    private HistoryPreferences preferences;
    private readonly List<HistoryItem> history;
    private IReadOnlyList<string> providerEntries = [];
    private double nextRefresh;
    private bool succeeded;
    private int total;
    private int verified;
    private int uncertain;
    private int unavailable;
    private bool ready;
    private bool closing;
    private string progress = "Ready to search";

    public MainWindow() : this(Catalog.Load(), SearchEngine.CreateClient(),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Atlas")) { }

    internal MainWindow(IReadOnlyList<Site> catalog, HttpClient client, string dataFolder)
    {
        this.catalog = catalog.Where(site => site.IsAvailable).ToArray();
        this.client = client;
        this.dataFolder = dataFolder;
        InitializeComponent();
        VersionLabel.Text = $"Atlas {typeof(App).Assembly.GetName().Version?.ToString(3)}";
        preferences = ReadLocal("history-preferences.json", ReadLocal("settings.json", new HistoryPreferences(true)));
        history = ReadLocal<List<HistoryItem>>("history.json", []);
        view = CollectionViewSource.GetDefaultView(results);
        view.Filter = FilterResult;
        ResultsList.ItemsSource = view;
        Filter.SelectedIndex = 0;
        Sort.SelectedIndex = 0;
        timer.Tick += (_, _) => TickProgress();
        noticeTimer.Tick += (_, _) => ClearNotice();
        Entries.EntriesChanged += EntriesChanged;
        Entries.Feedback += ShowNotice;
        DocumentTypes.ItemsSource = DocumentCategory.All;
        DocumentTypes.SelectedIndex = 0;
        publicSearchTimer.Tick += async (_, _) => await LoadPublicResults();
        GoogleResults.OpenInBrowserRequested += OpenInBrowser;
        StateChanged += (_, _) => MaxIcon.Data = System.Windows.Media.Geometry.Parse(
            WindowState == WindowState.Maximized ? "M0,3 H7 V10 H0 Z M3,3 V0 H10 V7 H7" : "M0,0 H9 V9 H0 Z");
        ready = true;
        ApplySort();
        Footer.Text = $"{this.catalog.Count:N0} sites available  /  Local processing";
        SyncProviderEntries();
        UpdateResults();
        Loaded += (_, _) => Entries.FocusInput();
    }

    private record HistoryPreferences(bool RememberHistory);
    private record HistoryItem(string Query, DateTimeOffset When, int Checked, int Verified, int Review, bool Cancelled)
    {
        public string Display => $"{Query}   ·   {When.LocalDateTime:g}   ·   {Checked} checks   ·   {Verified} verified"
            + (Cancelled ? "   ·   Cancelled" : "");
    }

    private void EntriesChanged()
    {
        ClearNotice();
        SyncProviderEntries();
    }

    private void SyncProviderEntries()
    {
        var terms = Entries.Values;
        Start.Content = terms.Length > 0 && !terms.Any(SearchTerms.IsAccountEntry) ? "Find mentions" : "Scan accounts";
        if (!terms.SequenceEqual(providerEntries) || WebTerm.ItemsSource is null)
        {
            providerEntries = terms;
            SetTerms(WebTerm, terms);
            SetTerms(DocumentTerm, terms);
        }
        if (terms.Length == 0)
        {
            requestedResults.Clear();
            WebResults.ClearResults();
            DocumentResults.ClearResults();
            ShowBingMentions();
        }
        GoogleSearch.IsEnabled = WebTerm.SelectedItem is string;
        SchedulePublicResults();

        static void SetTerms(ComboBox picker, string[] terms)
        {
            var selected = picker.SelectedItem as string;
            picker.ItemsSource = terms;
            picker.Visibility = terms.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            picker.SelectedIndex = terms.Length == 0 ? -1
                : Math.Max(0, Array.FindIndex(terms, term => string.Equals(term, selected, StringComparison.OrdinalIgnoreCase)));
        }
    }

    private void ResultsTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || e.Source != ResultsTabs) return;
        var accounts = ResultsTabs.SelectedItem == AccountsTab;
        AccountProgress.Visibility = accounts ? Visibility.Visible : Visibility.Collapsed;
        ResultsTabs.Margin = accounts ? new Thickness(0) : new Thickness(0, 10, 0, 0);
        SchedulePublicResults();
    }

    private void PublicSearchChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready) return;
        if (sender == WebTerm)
        {
            GoogleSearch.IsEnabled = WebTerm.SelectedItem is string;
            if (GoogleResults.Visibility == Visibility.Visible) ShowBingMentions();
        }
        SchedulePublicResults();
    }

    private async void ShowGoogleMentions(object sender, RoutedEventArgs e)
    {
        if (WebTerm.SelectedItem is not string term) return;
        WebResults.Visibility = Visibility.Collapsed;
        GoogleResults.Visibility = Visibility.Visible;
        BingMentions.Visibility = Visibility.Visible;
        await GoogleResults.LoadResultsAsync(PublicSearch.CreateGoogleUrl(term), dataFolder);
    }

    private void ShowBingMentions(object sender, RoutedEventArgs e) => ShowBingMentions();

    private void ShowBingMentions()
    {
        GoogleResults.Stop();
        GoogleResults.Visibility = Visibility.Collapsed;
        BingMentions.Visibility = Visibility.Collapsed;
        WebResults.Visibility = Visibility.Visible;
    }

    private void SchedulePublicResults()
    {
        publicSearchTimer.Stop();
        if (providerEntries.Count > 0 && ResultsTabs.SelectedItem is TabItem selected && selected != AccountsTab)
            publicSearchTimer.Start();
    }

    private async Task LoadPublicResults()
    {
        publicSearchTimer.Stop();
        var documents = ResultsTabs.SelectedItem == DocumentsTab;
        if (closing || (!documents && ResultsTabs.SelectedItem != MentionsTab)) return;
        var view = documents ? DocumentResults : WebResults;
        var picker = documents ? DocumentTerm : WebTerm;
        if (picker.SelectedItem is not string term || !SearchTerms.IsEntry(term)) return;
        var address = PublicSearch.CreateUrl(term, documents ? DocumentTypes.SelectedItem as DocumentCategory : null);
        if (requestedResults.GetValueOrDefault(view) == address) return;
        requestedResults[view] = address;
        await view.LoadResultsAsync(client, address);
    }

    private void ClearNotice()
    {
        noticeTimer.Stop();
        InputHint.Visibility = Visibility.Collapsed;
    }

    private void ShowNotice(string message)
    {
        InputHint.Text = message;
        InputHint.Visibility = Visibility.Visible;
        if (UIElementAutomationPeer.FromElement(InputHint) is { } peer)
            peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        noticeTimer.Stop();
        noticeTimer.Start();
    }

    private async void StartClick(object sender, RoutedEventArgs e) => await StartSearch();

    internal async Task StartSearch()
    {
        if (active is not null) return;
        ClearNotice();
        var entries = Entries.Values;
        var terms = SearchTerms.Parse(entries);
        if (terms.Usernames.Length + terms.Emails.Length == 0)
        {
            if (entries.Length > 0)
            {
                ResultsTabs.SelectedItem = MentionsTab;
                await LoadPublicResults();
            }
            else
            {
                ShowNotice("Enter a valid name, username or email.");
                Entries.FocusInput();
            }
            return;
        }

        var query = string.Join(", ", entries.Where(SearchTerms.IsAccountEntry));
        ResultsTabs.SelectedItem = AccountsTab;
        using var search = new CancellationTokenSource();
        active = search;
        results.Clear();
        verified = uncertain = unavailable = 0;
        total = catalog.Count * terms.Usernames.Length + terms.Emails.Length;
        succeeded = false;
        if (terms.Skipped > 0) ShowNotice("Full names are available in Web Mentions and Documents.");
        else if (Entries.HasInvalidDraft) ShowNotice("Invalid entries were skipped.");
        progress = "Checking public profiles";
        Start.IsEnabled = Entries.IsEnabled = false;
        Cancel.IsEnabled = true;
        Activity.Fill = (System.Windows.Media.Brush)FindResource("Accent");
        if (SystemParameters.ClientAreaAnimation)
            Activity.BeginAnimation(OpacityProperty, new DoubleAnimation(1, .34, TimeSpan.FromMilliseconds(650))
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        motion.Reset(motionClock.Elapsed.TotalSeconds);
        nextRefresh = 0;
        clock.Restart();
        timer.Start();
        TickProgress();
        bool cancelled = false, fault = false;
        try
        {
            await new SearchEngine(client).ScanAsync(catalog, terms, TimeSpan.FromSeconds(10), pending.Enqueue, search.Token);
            succeeded = true;
            progress = "Search complete";
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested)
        {
            cancelled = true;
            progress = "Search cancelled";
        }
        catch (Exception ex)
        {
            fault = true;
            Debug.WriteLine(ex);
            progress = "Search interrupted";
            if (!closing) ShowNotice("Search interrupted. Completed results are still available.");
        }
        finally
        {
            clock.Stop();
            active = null;
            if (!closing)
            {
                Render();
                TickProgress();
                Start.IsEnabled = Entries.IsEnabled = true;
                Cancel.IsEnabled = false;
                Activity.BeginAnimation(OpacityProperty, null);
                Activity.Opacity = 1;
                Activity.Fill = (System.Windows.Media.Brush)FindResource("Muted");
                if (preferences.RememberHistory && !fault)
                {
                    history.Insert(0, new HistoryItem(query, DateTimeOffset.Now, results.Count, verified, uncertain, cancelled));
                    if (history.Count > 50) history.RemoveRange(50, history.Count - 50);
                    SaveLocal("history.json", history);
                }
            }
        }
    }

    private void CancelClick(object sender, RoutedEventArgs e)
    {
        if (active is null) return;
        Cancel.IsEnabled = false;
        progress = "Cancelling";
        ProgressLabel.Text = progress;
        active.Cancel();
    }

    private void Render()
    {
        var changed = false;
        while (pending.TryDequeue(out var result))
        {
            results.Add(result);
            if (result.Verdict == Verdict.Verified) verified++;
            if (result.NeedsReview) uncertain++;
            if (result.Verdict == Verdict.Failed) unavailable++;
            changed = true;
        }

        var waiting = total - results.Count;
        var label = active is not null && progress != "Cancelling" && waiting is > 0 and <= 48
            ? "Finishing remaining checks" : progress;
        if (succeeded && unavailable > 0) label = "Complete · Some sites unavailable";
        if (ProgressLabel.Text != label)
        {
            ProgressLabel.Text = label;
            if (UIElementAutomationPeer.FromElement(ProgressLabel) is { } peer)
                peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        Checked.Text = $"{results.Count:N0} / {total:N0}";
        Elapsed.Text = $"{(int)clock.Elapsed.TotalMinutes:00}:{clock.Elapsed.Seconds:00}";
        if (changed || active is null || results.Count == 0) UpdateResults();
    }

    private void TickProgress()
    {
        var seconds = motionClock.Elapsed.TotalSeconds;
        if (seconds >= nextRefresh)
        {
            Render();
            nextRefresh = seconds + .09;
        }
        motion.Advance(results.Count, total, active is not null, succeeded, seconds);
        DrawProgress();
        if (active is null && (!SystemParameters.ClientAreaAnimation || motion.Position >= ProgressTarget))
            timer.Stop();
    }

    private double ProgressTarget => total == 0 ? 0 : succeeded ? 1 : Math.Min(.995, (double)results.Count / total);

    private void ProgressSizeChanged(object sender, SizeChangedEventArgs e) => DrawProgress();

    private void DrawProgress()
    {
        if (ProgressFill is null || ProgressLight is null) return;
        var animate = SystemParameters.ClientAreaAnimation;
        ProgressFill.Width = ProgressTrack.ActualWidth * (animate ? motion.Position : ProgressTarget);
        ProgressLight.Opacity = animate && active is not null ? 1 : 0;
        var travel = ProgressFill.Width + ProgressLight.Width;
        LightShift.X = travel * ((motionClock.Elapsed.TotalSeconds / 1.65) % 1) - ProgressLight.Width;
    }

    private bool FilterResult(object entry)
    {
        if (entry is not Result result) return false;
        var include = Filter.SelectedIndex switch
        {
            1 => result.Verdict == Verdict.Verified,
            2 => result.NeedsReview,
            3 => true,
            4 => result.Verdict == Verdict.Failed,
            _ => result.Verdict == Verdict.Verified || result.NeedsReview
        };
        var query = ResultQuery.Text.Trim();
        return include && (query.Length == 0 || result.Site.Contains(query, StringComparison.OrdinalIgnoreCase)
            || result.Category.Contains(query, StringComparison.OrdinalIgnoreCase)
            || result.Term.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        view.Refresh();
        UpdateResults();
    }

    private void SortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready) ApplySort();
    }

    private void ApplySort()
    {
        using (view.DeferRefresh())
        {
            view.SortDescriptions.Clear();
            if (Sort.SelectedIndex == 2) view.SortDescriptions.Add(new(nameof(Result.Term), ListSortDirection.Ascending));
            if (Sort.SelectedIndex == 3) view.SortDescriptions.Add(new(nameof(Result.Category), ListSortDirection.Ascending));
            if (Sort.SelectedIndex == 0) view.SortDescriptions.Add(new(nameof(Result.Verdict), ListSortDirection.Ascending));
            view.SortDescriptions.Add(new(nameof(Result.Site), ListSortDirection.Ascending));
        }
    }

    private void UpdateResults()
    {
        var visible = ResultsList.Items.Count;
        Showing.Text = visible == 1 ? "1 result" : $"{visible:N0} results";
        Export.IsEnabled = visible > 0;
        Empty.Visibility = visible == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = active is not null ? "Checking sites. Matching results will appear here."
            : total == 0 ? "Account matches will appear here."
            : "No results match the current filters.";
    }

    private void OpenProfile(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkContentElement { DataContext: Result { Url: { } path } }
            || !Uri.TryCreate(path, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        OpenInBrowser(uri);
    }

    private void OpenInBrowser(Uri uri)
    {
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Win32Exception) { ShowNotice("Atlas could not open your default browser."); }
    }

    private void ExportClick(object sender, RoutedEventArgs e)
    {
        var snapshot = view.Cast<Result>().ToArray();
        if (snapshot.Length == 0) return;
        var dialog = new SaveFileDialog { FileName = "Atlas-results", Filter = "CSV spreadsheet|*.csv|JSON data|*.json", OverwritePrompt = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            WriteExport(dialog.FileName, snapshot, json: dialog.FilterIndex == 2);
            ShowNotice(snapshot.Length == 1 ? "Exported 1 result." : $"Exported {snapshot.Length:N0} results.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowNotice("Atlas could not write to that location.");
        }
    }

    internal static void WriteExport(string fileName, Result[] snapshot, bool json)
    {
        if (json)
        {
            File.WriteAllText(fileName, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions
            { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } }));
            return;
        }

        using var output = new StreamWriter(fileName, false, new UTF8Encoding(true));
        output.WriteLine("Site,Category,Search term,Status,Evidence,URL");
        foreach (var result in snapshot)
            output.WriteLine(string.Join(",", new[] { result.Site, result.Category, result.Term, result.Status, result.Detail, result.Url ?? "" }.Select(CsvCell)));
    }

    private static string CsvCell(string value)
    {
        if (value.Length > 0 && "=+-@\t\r\n".Contains(value[0])) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private void CatalogCreditsClick(object sender, RoutedEventArgs e)
    {
        var (panel, dialog) = CreateDialog("Data credits", 440);
        panel.Children.Add(new TextBlock
        {
            Text = "Atlas uses site data from WhatsMyName, © 2015–2026 Micah Hoffman and contributors. Atlas combines the supplied lists and adapts some site rules and request headers. The adapted catalog is available under CC BY-SA 4.0.",
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 12)
        });
        var links = new TextBlock();
        AddLink("Catalog source", "https://github.com/WebBreacher/WhatsMyName");
        links.Inlines.Add("  /  ");
        AddLink("CC BY-SA 4.0", "https://creativecommons.org/licenses/by-sa/4.0/");
        panel.Children.Add(links);
        dialog.ShowDialog();

        void AddLink(string label, string address)
        {
            var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(label))
                { Foreground = (System.Windows.Media.Brush)FindResource("Accent") };
            link.Click += (_, _) => OpenInBrowser(new Uri(address));
            links.Inlines.Add(link);
        }
    }

    private void HistoryClick(object sender, RoutedEventArgs e)
    {
        var (panel, dialog) = CreateDialog("Search history", 600);
        var list = new ListBox { ItemsSource = history.ToArray(), DisplayMemberPath = nameof(HistoryItem.Display),
            MinHeight = 75, MaxHeight = 300, Background = (System.Windows.Media.Brush)FindResource("Background"),
            Foreground = (System.Windows.Media.Brush)FindResource("Ink"), BorderBrush = (System.Windows.Media.Brush)FindResource("Outline"),
            Margin = new(0, 0, 0, 12) };
        System.Windows.Automation.AutomationProperties.SetName(list, "Past searches");
        var hint = new TextBlock { Text = history.Count == 0 ? "No saved searches." : "Select a search to reuse its terms.", Margin = new(0, 0, 0, 10) };
        panel.Children.Add(hint);
        panel.Children.Add(list);
        var actions = new DockPanel { LastChildFill = false };
        var clear = new Button { Content = "Clear history", IsEnabled = history.Count > 0 };
        var reuse = new Button { Content = "Use selected", IsEnabled = false, IsDefault = true, Style = (Style)FindResource("Primary") };
        list.SelectionChanged += (_, _) => reuse.IsEnabled = list.SelectedItem is HistoryItem && active is null;
        reuse.Click += (_, _) =>
        {
            if (list.SelectedItem is not HistoryItem item || active is not null) return;
            var savedAccounts = System.Text.RegularExpressions.Regex.Split(item.Query, @"[,;\s]+")
                .Where(SearchTerms.IsAccountEntry);
            Entries.Restore(string.Join(", ", savedAccounts));
            dialog.Close();
            Entries.FocusInput();
        };
        clear.Click += (_, _) =>
        {
            if (MessageBox.Show(dialog, "Delete all saved searches from this PC?", "Clear search history", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try
            {
                File.Delete(Path.Combine(dataFolder, "history.json"));
                history.Clear();
                list.ItemsSource = Array.Empty<HistoryItem>();
                hint.Text = "No saved searches.";
                clear.IsEnabled = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                hint.Text = "Atlas could not clear the saved history.";
            }
        };
        DockPanel.SetDock(reuse, Dock.Right);
        actions.Children.Add(clear);
        actions.Children.Add(reuse);
        panel.Children.Add(actions);
        var remember = new CheckBox { Content = "Save future account searches", IsChecked = preferences.RememberHistory, Margin = new(0, 12, 0, 0) };
        remember.Click += (_, _) =>
        {
            preferences = new HistoryPreferences(remember.IsChecked == true);
            SaveLocal("history-preferences.json", preferences);
        };
        panel.Children.Add(remember);
        dialog.ShowDialog();
    }

    private (StackPanel Panel, Window Dialog) CreateDialog(string title, double width)
    {
        var panel = new StackPanel { Margin = new Thickness(22) };
        var dialog = new Window { Owner = this, Title = title, Width = width, Content = panel,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = (System.Windows.Media.Brush)FindResource("Panel"),
            Foreground = (System.Windows.Media.Brush)FindResource("Ink"), FontFamily = FontFamily, FontSize = FontSize };
        dialog.SourceInitialized += (_, _) =>
        {
            int dark = 1;
            var handle = new System.Windows.Interop.WindowInteropHelper(dialog).Handle;
            _ = DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
        };
        dialog.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 23, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 16) });
        return (panel, dialog);
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private T ReadLocal<T>(string name, T fallback)
    {
        try
        {
            var file = Path.Combine(dataFolder, name);
            return File.Exists(file) ? JsonSerializer.Deserialize<T>(File.ReadAllText(file)) ?? fallback : fallback;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return fallback;
        }
    }

    private void SaveLocal<T>(string name, T value)
    {
        try
        {
            Directory.CreateDirectory(dataFolder);
            var file = Path.Combine(dataFolder, name);
            var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(value));
                File.Move(temp, file, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowNotice("Atlas could not save local search history.");
        }
    }

    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        closing = true;
        active?.Cancel();
        timer.Stop();
        noticeTimer.Stop();
        publicSearchTimer.Stop();
        WebResults.Dispose();
        GoogleResults.Dispose();
        DocumentResults.Dispose();
        client.Dispose();
        base.OnClosed(e);
    }
}
