using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Atlas;

internal static class Program
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    private const string Account = "atlas-fixture";
    private const string Email = "atlas-fixture@example.test";

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            EngineChecks().GetAwaiter().GetResult();
            ExperienceChecks();
            if (args.Contains("--desktop")) DesktopChecks();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static async Task EngineChecks()
    {
        var catalog = Catalog.Load();
        Assert(catalog.Count == 691 && catalog.Any(site => site.Name == "osu!" && !site.HasSignature), "both provided catalog files");
        Assert(catalog.Count(site => site.IsAvailable) == 682, "all supported sites enabled");
        Assert(catalog.Count(site => site.IsAvailable && new Result(site.Name, site.Category, Account, Verdict.Verified, "").IsAdult) == 39,
            "adult-content labeling");
        var terms = SearchTerms.Parse($"{Account}, {Account.ToUpperInvariant()} {Email} ! !");
        Assert(terms.Usernames.SequenceEqual([Account]) && terms.Emails.SequenceEqual([Email]) && terms.Skipped == 2, "term parsing");

        using var handler = new ProfileServer();
        using var http = new HttpClient(handler);
        var engine = new SearchEngine(http);
        foreach (var (name, expected) in new (string, Verdict)[]
        {
            ("profile", Verdict.Verified), ("missing", Verdict.NotFound), ("catchall", Verdict.Unreliable),
            ("substring", Verdict.Uncertain), ("challenge", Verdict.Failed), ("rate", Verdict.Failed),
            ("redirect", Verdict.Verified), ("external", Verdict.Failed), ("post", Verdict.Verified),
            ("soft404", Verdict.NotFound), ("inconclusive", Verdict.Uncertain), ("unsigned", Verdict.Uncertain)
        })
        {
            var result = await engine.CheckAsync(Rule(name), Account, Timeout, CancellationToken.None);
            Assert(result.Verdict == expected, $"{name} returned {expected}. Actual {result.Verdict}: {result.Detail}");
            if (expected is Verdict.Verified) Assert(result.HasLink, $"{name} has a profile URL");
        }
        Assert(handler.ControlCount > 0, "random controls sent");
        var timeout = await engine.CheckAsync(Rule("slow"), Account, TimeSpan.FromMilliseconds(60), CancellationToken.None);
        Assert(timeout is { Verdict: Verdict.Failed, Detail: "Request timed out" }, "request deadline");

        var completed = new ConcurrentQueue<Result>();
        await engine.ScanAsync([Rule("profile"), Rule("rate")], terms, Timeout, completed.Enqueue, CancellationToken.None);
        Assert(completed.Count == 3 && completed.Count(result => result.Verdict == Verdict.Verified) == 2, "finished check accounting and hashed Gravatar");
        using var stop = new CancellationTokenSource(70);
        try
        {
            await engine.ScanAsync([Rule("slow")], new([Account], [], 0), Timeout, _ => throw new Exception("Cancelled check counted as complete"), stop.Token);
            throw new Exception("Cancellation failed");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        await LoopbackCheck();
        Console.WriteLine("Passed catalog, parsing, verification, controls, redirects, challenges, POST, Gravatar, timeouts, cancellation and loopback HTTP.");
    }

    private static void ExperienceChecks()
    {
        var motion = new ProgressMotion();
        motion.Reset(0);
        for (var frame = 1; frame <= 180; frame++)
        {
            var before = motion.Position;
            var completed = frame switch { < 5 => 0, < 25 => frame * 20, < 140 => 636, < 180 => 642, _ => 644 };
            motion.Advance(completed, 644, running: true, succeeded: false, seconds: frame / 30d);
            Assert(motion.Position >= before && motion.Position - before < .15, "smooth monotonic steps during a burst and slow tail");
            Assert(motion.Position < 1 && motion.Position <= completed / 644d + .00001, "visual position stays under actual completion");
        }
        for (var frame = 181; frame <= 220; frame++)
            motion.Advance(644, 644, running: false, succeeded: true, seconds: frame / 30d);
        Assert(motion.Position == 1, "visual position reaches full width after completion");

        var google = PublicSearch.CreateUrl("atlas+audit@example.test", SearchProvider.Google);
        Assert(google.Host == "www.google.com" && Uri.UnescapeDataString(google.Query) == "?q=\"atlas+audit@example.test\"",
            "Google opens an exact entry without corrupting email punctuation");
        foreach (var category in DocumentCategory.All)
        {
            var bing = PublicSearch.CreateUrl(Account, SearchProvider.Bing, category);
            var query = Uri.UnescapeDataString(bing.Query);
            Assert(bing.Host == "www.bing.com" && query.StartsWith($"?q=\"{Account}\" ")
                && category.Extensions.All(extension => query.Contains($"filetype:{extension}")), category.Name);
        }
        Assert(!SearchTerms.IsEntry("hello\"OR@example.test"), "a pasted address cannot break quoted public search terms");
        Console.WriteLine("Passed adaptive burst and tail progress, public search URL encoding, and all seven document categories.");
    }

    private static async Task LoopbackCheck()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        async Task Serve()
        {
            for (var index = 0; index < 2; index++)
            {
                using var connection = await listener.AcceptTcpClientAsync(deadline.Token);
                await using var stream = connection.GetStream();
                using var reader = new StreamReader(stream, leaveOpen: true);
                var first = await reader.ReadLineAsync(deadline.Token);
                while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 }) { }
                var present = first?.StartsWith($"GET /{Account} ", StringComparison.Ordinal) == true;
                var body = present ? $"profile-marker: {Account}" : "missing-marker";
                var status = present ? "200 OK" : "404 Not Found";
                var response = Encoding.UTF8.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
                await stream.WriteAsync(response, deadline.Token);
            }
        }

        var server = Serve();
        using var client = SearchEngine.CreateClient();
        var site = Rule("profile") with { Address = $"http://127.0.0.1:{port}/{{account}}" };
        var result = await new SearchEngine(client).CheckAsync(site, Account, Timeout, deadline.Token);
        Assert(result.Verdict == Verdict.Verified, "public-profile HTTP protocol through the production client");
        await server;
    }

    private static void DesktopChecks()
    {
        var directory = Directory.CreateTempSubdirectory("atlas-checks-");
        try
        {
            var app = new App();
            app.InitializeComponent();
            var client = new HttpClient(new ProfileServer());
            var opened = new List<Uri>();
            var window = new MainWindow([Rule("profile"), Rule("delayed"), Rule("rate") with { Category = "xx NSFW xx" }],
                client, directory.FullName, opened.Add)
                { Title = "Atlas — controlled QA" };
            Exception? failure = null;
            window.Loaded += async (_, _) =>
            {
                try
                {
                    var entries = (EntryBox)window.FindName("Entries");
                    var query = (TextBox)entries.FindName("Query");
                    var chips = (WrapPanel)entries.FindName("Chips");
                    var label = (TextBlock)window.FindName("ProgressLabel");
                    var fill = (Border)window.FindName("ProgressFill");
                    var track = (Grid)window.FindName("ProgressTrack");
                    var checks = (TextBlock)window.FindName("Checked");
                    var tabs = (TabControl)window.FindName("ResultsTabs");

                    query.Text = Account;
                    query.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(query)!, 0, Key.Enter)
                        { RoutedEvent = UIElement.KeyDownEvent });
                    Assert(query.Text == "" && entries.Values.SequenceEqual([Account]), "Enter commits a chip");
                    var pasted = new DataObject(DataFormats.UnicodeText, $"{Account.ToUpperInvariant()}, {Email}, other-atlas");
                    query.RaiseEvent(new DataObjectPastingEventArgs(pasted, false, DataFormats.UnicodeText));
                    Assert(entries.Values.SequenceEqual([Account, Email, "other-atlas"]), "comma paste creates chips and suppresses duplicates");
                    var remove = ((StackPanel)((Border)chips.Children[2]).Child).Children.OfType<Button>().Single();
                    remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert(entries.Values.SequenceEqual([Account, Email]), "removing a chip updates the search immediately");
                    await Until(() => chips.Children.Count == 2);

                    tabs.SelectedItem = window.FindName("MentionsTab");
                    ((ComboBox)window.FindName("WebTerm")).SelectedItem = Email;
                    ((Button)window.FindName("GoogleSearch")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert(opened.Count == 1 && opened[0] == PublicSearch.CreateUrl(Email, SearchProvider.Google),
                        "Web Mentions opens the selected entry with the selected provider");
                    tabs.SelectedItem = window.FindName("DocumentsTab");
                    ((ComboBox)window.FindName("DocumentProvider")).SelectedItem = SearchProvider.Bing;
                    var options = (ItemsControl)window.FindName("DocumentOptions");
                    await Until(() => options.ItemContainerGenerator.ContainerFromIndex(1) is not null);
                    var documentButton = FindButton(options.ItemContainerGenerator.ContainerFromIndex(1));
                    documentButton!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert(opened.Count == 2 && opened[1] == PublicSearch.CreateUrl(Account, SearchProvider.Bing, DocumentCategory.All[1]),
                        "Documents opens the chosen file category through Bing");

                    entries.Restore(Account);
                    Assert(chips.Children.Count == 0 && query.Text == Account, "single entry can be scanned straight from the field");
                    var first = window.StartSearch();
                    Assert(tabs.SelectedItem == window.FindName("AccountsTab"), "account scan returns to Accounts");
                    await Until(() => fill.ActualWidth > 0 && checks.Text == "2 / 3");
                    var initialWidth = fill.ActualWidth;
                    if (SystemParameters.ClientAreaAnimation) await Until(() => fill.ActualWidth > initialWidth);
                    Assert(fill.ActualWidth < track.ActualWidth, "bar stays below full width during a slow check");
                    window.Width = 810;
                    await Until(() => window.ActualWidth < 830);
                    Assert(label.Text.Contains("remaining"), "slow check communicates active progress");
                    await first;
                    await Until(() => fill.Width == track.ActualWidth);
                    Assert(label.Text.StartsWith("Complete") && checks.Text == "3 / 3", "completion progress and count");
                    var list = (ListBox)window.FindName("ResultsList");
                    Assert(list.Items.Count == 2, "matches filter");
                    ((ComboBox)window.FindName("Filter")).SelectedIndex = 3;
                    Assert(list.Items.Count == 3, "all checks filter");
                    Assert(list.Items.Cast<Result>().Single(result => result.Site == "rate").IsAdult, "adult result marked in the Accounts table");
                    ((TextBox)window.FindName("ResultQuery")).Text = "rate";
                    Assert(list.Items.Count == 1, "site filter");
                    ((TextBox)window.FindName("ResultQuery")).Clear();
                    var snapshot = list.Items.Cast<Result>().ToArray();
                    var csv = Path.Combine(directory.FullName, "results.csv");
                    var json = Path.Combine(directory.FullName, "results.json");
                    MainWindow.WriteExport(csv, snapshot, json: false);
                    MainWindow.WriteExport(json, snapshot, json: true);
                    Assert(File.ReadAllLines(csv).Length == 4 && File.ReadAllText(csv).Contains("https://fixture.test"),
                        "CSV export contains three result rows and profile URLs");
                    using var exported = System.Text.Json.JsonDocument.Parse(File.ReadAllText(json));
                    Assert(exported.RootElement.GetArrayLength() == 3 && exported.RootElement[0].GetProperty("Verdict").GetString() == "Verified",
                        "JSON export includes result classifications");

                    var second = window.StartSearch();
                    await Until(() => checks.Text == "2 / 3");
                    ((Button)window.FindName("Cancel")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await second;
                    Assert(label.Text == "Search cancelled" && checks.Text == "2 / 3", "cancel keeps partial progress");
                    Assert(((Button)window.FindName("Start")).IsEnabled && File.Exists(Path.Combine(directory.FullName, "history.json")), "retry and local history");
                    Console.WriteLine("Passed desktop entry chips, browser routing, account progress, resizing, adult labels, filters, CSV and JSON exports, cancellation and history.");
                }
                catch (Exception ex) { failure = ex; }
                finally
                {
                    if (Environment.GetEnvironmentVariable("ATLAS_CHECKS_KEEP_OPEN") != "1") window.Close();
                }
            };
            app.Run(window);
            if (failure is not null) throw failure;
        }
        finally { directory.Delete(recursive: true); }
    }

    private static Button? FindButton(DependencyObject element)
    {
        if (element is Button button) return button;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            if (FindButton(VisualTreeHelper.GetChild(element, i)) is { } child) return child;
        return null;
    }

    private static async Task Until(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(3500);
        while (!condition()) await Task.Delay(20, deadline.Token);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static Site Rule(string name)
    {
        var url = "https://fixture.test/" + name;
        return new Site(name, "test", url + "/{account}", name == "unsigned" ? 0 : 200,
            name == "unsigned" ? null : "profile-marker", name == "unsigned" ? 0 : name == "soft404" ? 200 : 404,
            "missing-marker", Post: name == "post" ? "username={account}" : null, Profile: url + "/{account}");
    }

    private sealed class ProfileServer : HttpMessageHandler
    {
        private int controls;
        public int ControlCount => controls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            if (url.Host == "gravatar.com")
            {
                Assert(url.AbsolutePath.Length == "/avatar/".Length + 64 && url.Query == "?d=404" && !url.AbsoluteUri.Contains('@'), "Gravatar receives a SHA-256 hash");
                var image = new ByteArrayContent([0, 1, 2]);
                image.Headers.ContentType = new("image/png");
                return new(HttpStatusCode.OK) { Content = image };
            }

            var parts = url.AbsolutePath.Trim('/').Split('/');
            var name = parts[0];
            var account = parts[1];
            if (name == "post")
                Assert(request.Method == HttpMethod.Post && await request.Content!.ReadAsStringAsync(token) == "username=" + account, "POST body");
            if (name == "slow") await Task.Delay(10000, token);
            if (name == "delayed") await Task.Delay(850, token);
            if (name == "challenge") return Response(200, $"<title>Just a moment</title> profile-marker {account}");
            if (name == "rate") return Response(429, "");
            if (name == "external") return Redirect("https://different.test/" + account);
            if (name == "redirect") return Redirect("/profile/" + account);
            if (account != Account)
            {
                Interlocked.Increment(ref controls);
                if (name == "inconclusive") return Response(503, "");
                if (name == "catchall") return Response(200, "profile-marker " + account);
                return Response(404, "missing-marker");
            }
            if (name == "missing") return Response(404, "missing-marker");
            if (name == "soft404") return Response(200, "profile-marker missing-marker");
            if (name == "substring") return Response(200, "profile-marker longer-" + account + "-name");
            return Response(200, "profile-marker " + account);
        }

        private static HttpResponseMessage Response(int status, string body) => new((HttpStatusCode)status) { Content = new StringContent(body) };
        private static HttpResponseMessage Redirect(string url) => new(HttpStatusCode.Redirect)
            { Headers = { Location = new Uri(url, UriKind.RelativeOrAbsolute) } };
    }
}
