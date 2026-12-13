using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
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
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly ICollectionView view;
    private readonly string dataFolder;
    private CancellationTokenSource? active;
    private SearchSettings settings;
    private List<HistoryItem> history;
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
        this.catalog = catalog;
        this.client = client;
        this.dataFolder = dataFolder;
        InitializeComponent();
        VersionLabel.Text = $"Atlas {typeof(App).Assembly.GetName().Version?.ToString(3)}";
        settings = ReadLocal("settings.json", new SearchSettings(false, true, 10));
        history = ReadLocal<List<HistoryItem>>("history.json", []);
        view = CollectionViewSource.GetDefaultView(results);
        view.Filter = FilterResult;
        ResultsList.ItemsSource = view;
        Filter.SelectedIndex = 0;
        Sort.SelectedIndex = 0;
        timer.Tick += (_, _) => Render();
        StateChanged += (_, _) => MaxIcon.Data = System.Windows.Media.Geometry.Parse(
            WindowState == WindowState.Maximized ? "M0,3 H7 V10 H0 Z M3,3 V0 H10 V7 H7" : "M0,0 H9 V9 H0 Z");
        ready = true;
        ApplySort();
        RefreshFooter();
        UpdateResults();
        Loaded += (_, _) => Query.Focus();
    }

    private record SearchSettings(bool AdultSites, bool RememberHistory, int TimeoutSeconds);
    private record HistoryItem(string Query, DateTimeOffset When, int Checked, int Verified, int Review, bool Cancelled)
    {
        public string Display => $"{Query}   ·   {When.LocalDateTime:g}   ·   {Checked} checks   ·   {Verified} verified"
            + (Cancelled ? "   ·   Cancelled" : "");
    }

    private IEnumerable<Site> EnabledSites() => catalog.Where(site => site.IsAvailable && (settings.AdultSites || !site.IsAdult));

    private void QueryChanged(object sender, TextChangedEventArgs e)
    {
        if (Placeholder is not null) Placeholder.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void QueryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await StartSearch();
    }

    private async void StartClick(object sender, RoutedEventArgs e) => await StartSearch();

    internal async Task StartSearch()
    {
        if (active is not null) return;
        var query = Query.Text.Trim();
        var terms = SearchTerms.Parse(query);
        if (terms.Usernames.Length + terms.Emails.Length == 0)
        {
            InputHint.Text = "Enter an email or a username with 3–64 letters, numbers, periods, underscores or hyphens.";
            Query.Focus();
            return;
        }

        var sites = EnabledSites().ToArray();
        using var search = new CancellationTokenSource();
        active = search;
        results.Clear();
        verified = uncertain = unavailable = 0;
        total = sites.Length * terms.Usernames.Length + terms.Emails.Length;
        var timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 4, 25));
        InputHint.Text = terms.Skipped > 0
            ? $"{terms.Skipped:N0} invalid entries skipped. Searches use the remaining usernames and emails."
            : "Separate multiple entries with commas. For emails, Atlas checks the username part and sends a hash to Gravatar.";
        progress = "Checking public profiles";
        Start.IsEnabled = Query.IsEnabled = false;
        Cancel.IsEnabled = true;
        Activity.Fill = (System.Windows.Media.Brush)FindResource("Accent");
        Activity.BeginAnimation(OpacityProperty, new DoubleAnimation(1, .28, TimeSpan.FromMilliseconds(620))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        ProgressFill.BeginAnimation(WidthProperty, null);
        ProgressFill.Width = 0;
        clock.Restart();
        timer.Start();
        Render();
        bool cancelled = false, fault = false;
        try
        {
            await new SearchEngine(client).ScanAsync(sites, terms, timeout, pending.Enqueue, search.Token);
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
            if (!closing) InputHint.Text = "Atlas hit an unexpected error. You can export the checks that finished or try again.";
        }
        finally
        {
            clock.Stop();
            timer.Stop();
            active = null;
            if (!closing)
            {
                Render();
                if (!fault && unavailable > 0)
                    InputHint.Text += unavailable == 1 ? " 1 check was unavailable." : $" {unavailable:N0} checks were unavailable.";
                Start.IsEnabled = Query.IsEnabled = true;
                Cancel.IsEnabled = false;
                Activity.BeginAnimation(OpacityProperty, null);
                Activity.Opacity = 1;
                Activity.Fill = (System.Windows.Media.Brush)FindResource("Muted");
                if (settings.RememberHistory && !fault)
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
        var label = active is not null && progress != "Cancelling" && waiting <= 48
            ? $"Waiting on {waiting:N0} remaining {(waiting == 1 ? "check" : "checks")}" : progress;
        if (ProgressLabel.Text != label)
        {
            ProgressLabel.Text = label;
            if (UIElementAutomationPeer.FromElement(ProgressLabel) is { } peer)
                peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        var fraction = total == 0 ? 0 : (double)results.Count / total;
        Checked.Text = $"{results.Count:N0} / {total:N0}";
        Verified.Text = verified.ToString("N0");
        Uncertain.Text = uncertain.ToString("N0");
        Percent.Text = $"{Math.Floor(fraction * 100):0}%";
        Elapsed.Text = $"{(int)clock.Elapsed.TotalMinutes:00}:{clock.Elapsed.Seconds:00}";
        if (changed) AnimateProgress();
        UpdateResults();
    }

    private void ProgressSizeChanged(object sender, SizeChangedEventArgs e) => AnimateProgress();

    private void AnimateProgress()
    {
        var width = total == 0 ? 0 : ProgressTrack.ActualWidth * results.Count / total;
        ProgressFill.BeginAnimation(WidthProperty, new DoubleAnimation(width, TimeSpan.FromMilliseconds(210))
            { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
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
        Showing.Text = visible.ToString("N0");
        Export.IsEnabled = visible > 0;
        Empty.Visibility = visible == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = active is not null ? "Checking sites. Matching results will appear here."
            : total == 0 ? "Verified and uncertain matches will appear here."
            : "No results match the current filters.";
    }

    private void OpenProfile(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkContentElement { DataContext: Result { Url: { } path } }
            || !Uri.TryCreate(path, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Win32Exception) { InputHint.Text = "Atlas could not open your default browser."; }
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
            InputHint.Text = snapshot.Length == 1 ? "Exported 1 displayed result." : $"Exported {snapshot.Length:N0} displayed results.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            InputHint.Text = "Atlas could not write to that location.";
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

    private void SettingsClick(object sender, RoutedEventArgs e)
    {
        var (panel, dialog) = CreateDialog("Settings", 420);
        var adults = new CheckBox { Content = "Include adult sites", IsChecked = settings.AdultSites, Margin = new(0, 0, 0, 12) };
        var remember = new CheckBox { Content = "Save search history on this PC", IsChecked = settings.RememberHistory, Margin = new(0, 0, 0, 15) };
        panel.Children.Add(adults);
        panel.Children.Add(remember);
        panel.Children.Add(new TextBlock { Text = "Timeout per request", Margin = new(0, 0, 0, 5) });
        var timeout = new ComboBox { Height = 33, Width = 160, HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new(0, 0, 0, 17), ItemsSource = new[] { 5, 10, 15, 25 }.Select(seconds => $"{seconds} seconds").ToArray() };
        timeout.SelectedItem = $"{settings.TimeoutSeconds} seconds";
        System.Windows.Automation.AutomationProperties.SetName(timeout, "Timeout per request");
        panel.Children.Add(timeout);
        panel.Children.Add(new TextBlock { Text = "Settings apply to the next search. Atlas stores history in your Windows user profile.",
            Foreground = (System.Windows.Media.Brush)FindResource("Soft"), TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 16) });
        var save = new Button { Content = "Save settings", IsDefault = true, Style = (Style)FindResource("Primary"), HorizontalAlignment = HorizontalAlignment.Right };
        save.Click += (_, _) =>
        {
            var seconds = int.Parse((timeout.SelectedItem as string ?? "10").Split(' ')[0], CultureInfo.InvariantCulture);
            settings = new SearchSettings(adults.IsChecked == true, remember.IsChecked == true, seconds);
            SaveLocal("settings.json", settings);
            dialog.Close();
            RefreshFooter();
        };
        var attribution = new TextBlock { Margin = new(0, 0, 0, 13) };
        AddAttribution("WhatsMyName data", "https://github.com/WebBreacher/WhatsMyName");
        attribution.Inlines.Add("  /  ");
        AddAttribution("CC BY-SA 4.0", "https://creativecommons.org/licenses/by-sa/4.0/");
        panel.Children.Add(attribution);
        panel.Children.Add(save);

        void AddAttribution(string label, string address)
        {
            var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(label))
                { NavigateUri = new Uri(address), Foreground = (System.Windows.Media.Brush)FindResource("Accent") };
            link.RequestNavigate += (_, args) =>
            {
                try { Process.Start(new ProcessStartInfo(args.Uri.AbsoluteUri) { UseShellExecute = true }); }
                catch (Win32Exception) { }
            };
            attribution.Inlines.Add(link);
        }
        dialog.ShowDialog();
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
            Query.Text = item.Query;
            dialog.Close();
            Query.Focus();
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
            InputHint.Text = "Atlas could not save local settings or history.";
        }
    }

    private void RefreshFooter() => Footer.Text = $"{EnabledSites().Count():N0} sites available  /  Local processing";
    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        closing = true;
        active?.Cancel();
        timer.Stop();
        client.Dispose();
        base.OnClosed(e);
    }
}
