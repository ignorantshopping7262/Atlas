using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Atlas;
using Microsoft.Win32.SafeHandles;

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
            if (args is ["--portable-zip", var archive])
            {
                CheckPortableArchive(archive).GetAwaiter().GetResult();
                return 0;
            }
            EngineChecks().GetAwaiter().GetResult();
            ExperienceChecks().GetAwaiter().GetResult();
            if (args.Contains("--desktop")) DesktopChecks(args.Contains("--live-rss"), args.Contains("--live-google"));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static async Task CheckPortableArchive(string archive)
    {
        var directory = Directory.CreateTempSubdirectory("Atlas ZIP & extract ");
        try
        {
            ZipFile.ExtractToDirectory(archive, directory.FullName);
            var root = directory.GetDirectories().Single().FullName;
            var executable = Path.Combine(root, "portable", "Atlas.exe");
            Assert(File.Exists(executable), "Atlas.exe is included in the repository ZIP");
            Assert(!Directory.EnumerateFiles(root, "*.ps1", SearchOption.AllDirectories).Any(), "the ZIP has no PowerShell scripts");
            using var launcher = Process.Start(new ProcessStartInfo(Path.Combine(root, "Atlas.cmd")) { UseShellExecute = true })
                ?? throw new InvalidOperationException("The ZIP launcher did not start.");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (!deadline.IsCancellationRequested)
            {
                foreach (var process in Process.GetProcessesByName("Atlas"))
                {
                    using (process)
                    {
                        if (process.MainWindowHandle == IntPtr.Zero || !HasExecutablePath(process, executable))
                            continue;
                        Assert(process.CloseMainWindow() && process.WaitForExit(10000), "Atlas closes normally");
                        Console.WriteLine("Atlas opened and closed from the extracted GitHub ZIP.");
                        return;
                    }
                }
                await Task.Delay(150);
            }
            throw new InvalidOperationException("Atlas did not open a window from the extracted ZIP.");
        }
        finally
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    directory.Delete(recursive: true);
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt < 20)
                    {
                        await Task.Delay(250);
                        continue;
                    }
                    Console.Error.WriteLine($"Could not remove the test extraction at {directory.FullName}: {ex.Message}");
                    break;
                }
            }
        }
    }

    // Enumerating process modules can fail across architectures on Windows on Arm.
    private static bool HasExecutablePath(Process process, string expectedPath)
    {
        var path = new StringBuilder(1024);
        var length = path.Capacity;
        return QueryFullProcessImageName(process.SafeHandle, 0, path, ref length)
            && string.Equals(path.ToString(), expectedPath, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder path, ref int length);

    private static async Task EngineChecks()
    {
        var catalog = Catalog.Load();
        Assert(catalog.Count == 691 && catalog.Count(site => site.IsAvailable) == 682,
            "both original catalogs are embedded with all active rules enabled");
        Assert(catalog.Single(site => site.Name == "osu!") is { IsAvailable: true, HasSignature: false },
            "CSV-only profile links are included with manual review");
        Assert(catalog.Single(site => site.Name == "Disqus") is { Address: "https://disqus.com/by/{account}/", HasSignature: false },
            "the restored Disqus entry uses a public profile without a key");
        Assert(!catalog.Any(site => site.Name == "LinkedIn"), "the later catalog additions are excluded");
        var terms = SearchTerms.Parse(SearchTerms.Split($"{Account}, {Account.ToUpperInvariant()}, {Email}, !, !"));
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

    private static async Task ExperienceChecks()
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

        var exact = PublicSearch.CreateUrl("atlas+audit@example.test");
        Assert(exact.Host == "www.bing.com" && Uri.UnescapeDataString(exact.Query) == "?format=rss&q=\"atlas+audit@example.test\"",
            "exact entry query preserves email punctuation");
        foreach (var category in DocumentCategory.All)
        {
            var bing = PublicSearch.CreateUrl(Account, category);
            var query = Uri.UnescapeDataString(bing.Query);
            Assert(bing.Host == "www.bing.com" && query.StartsWith($"?format=rss&q=\"{Account}\" ")
                && category.Extensions.All(extension => query.Contains($"filetype:{extension}")), category.Name);
        }
        const string fullName = "Atlas Cranes Example";
        var names = SearchTerms.Split($"  \"Atlas   Cranes Example\", {Account}\n{Email}").ToArray();
        Assert(names.SequenceEqual([fullName, Account, Email]) && SearchTerms.IsEntry(fullName),
            "spaces and optional quotes keep a full name in one entry");
        var accountTerms = SearchTerms.Parse(names);
        Assert(accountTerms.Usernames.SequenceEqual([Account]) && accountTerms.Emails.SequenceEqual([Email]) && accountTerms.Skipped == 1,
            "the account scan does not submit individual words from a full name");
        Assert(Uri.UnescapeDataString(PublicSearch.CreateUrl(fullName).Query) == $"?format=rss&q=\"{fullName}\"",
            "Web Mentions sends the whole name as an exact phrase");
        var google = PublicSearch.CreateGoogleUrl(fullName);
        Assert(google.Host == "www.google.com" && google.AbsolutePath == "/search"
            && Uri.UnescapeDataString(google.Query) == $"?q=\"{fullName}\"",
            "Google uses the same full-name phrase on its public results page");
        Assert(!SearchTerms.IsEntry("hello\"OR@example.test"), "a pasted address cannot break quoted public search terms");
        Assert(PublicSearch.TryResultAddress("https://example.test/atlas-fixture", out _)
            && !PublicSearch.TryResultAddress("file:///C:/test.txt", out _)
            && !PublicSearch.TryResultAddress("http://127.0.0.1/test", out _)
            && !PublicSearch.TryResultAddress("https://192.168.1.1/test", out _), "results allow public web addresses");
        using var client = new HttpClient(new ProfileServer());
        var feed = await PublicSearch.FetchAsync(client, exact, CancellationToken.None);
        Assert(feed.Results.Select(result => result.Title).SequenceEqual(["First result", "Second result"])
            && feed.Results[0].Description == "A useful snippet."
            && feed.Results[0].Site == "example.test"
            && feed.Copyright == "Bing results for personal use", "RSS preserves ranking and plain-text snippets");
        Console.WriteLine("Passed adaptive burst and tail progress, native RSS result parsing, and all seven document categories.");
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

    private static void DesktopChecks(bool liveRss, bool liveGoogle)
    {
        var directory = Directory.CreateTempSubdirectory("atlas-checks-");
        try
        {
            var app = new App();
            app.InitializeComponent();
            using var liveClient = liveRss ? SearchEngine.CreateClient() : null;
            using var server = new ProfileServer(liveClient);
            var client = new HttpClient(server, disposeHandler: false);
            var opened = server.FeedRequests;
            var window = new MainWindow([Rule("profile"), Rule("delayed"), Rule("rate") with { Category = "xx NSFW xx" }],
                client, directory.FullName) { Title = liveRss ? "Atlas — live results QA" : "Atlas — controlled QA" };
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

                    await Task.Delay(750);
                    Assert(opened.Count == 0, "Accounts does not send an entry to web search");
                    tabs.SelectedItem = window.FindName("MentionsTab");
                    await Until(() => opened.Count == 1);
                    Assert(opened.ToArray()[0] == PublicSearch.CreateUrl(Account), "Web Mentions loads on selection with no search button");
                    var webResults = (PublicResultsView)window.FindName("WebResults");
                    var cards = (ListBox)webResults.FindName("Results");
                    await Until(() => cards.Items.Count > 0 && cards.Visibility == Visibility.Visible);
                    Assert(cards.Items[0] is PublicSearch.FeedResult { Title.Length: > 0 }, "live or controlled RSS displays native result cards");
                    ((ComboBox)window.FindName("WebTerm")).SelectedItem = Email;
                    await Until(() => opened.Count == 2);
                    Assert(opened.ToArray()[1] == PublicSearch.CreateUrl(Email), "changing entries automatically refreshes Web Mentions");
                    tabs.SelectedItem = window.FindName("DocumentsTab");
                    await Until(() => opened.Count == 3);
                    Assert(opened.ToArray()[2] == PublicSearch.CreateUrl(Account, DocumentCategory.All[0]), "Documents automatically loads all formats");
                    ((ComboBox)window.FindName("DocumentTypes")).SelectedIndex = 1;
                    await Until(() => opened.Count == 4);
                    Assert(opened.ToArray()[3] == PublicSearch.CreateUrl(Account, DocumentCategory.All[1]), "changing the category automatically refreshes Documents");
                    tabs.SelectedItem = window.FindName("MentionsTab");
                    await Task.Delay(750);
                    Assert(opened.Count == 4, "returning to an unchanged results tab keeps the existing page");

                    tabs.SelectedItem = window.FindName("AccountsTab");
                    entries.Restore("");
                    const string fullName = "Atlas Cranes Example";
                    query.Text = fullName;
                    query.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(query)!, 0, Key.Enter)
                        { RoutedEvent = UIElement.KeyDownEvent });
                    Assert(chips.Children.Count == 1 && entries.Values.SequenceEqual([fullName]), "Enter saves the full name as one chip");
                    var scanButton = (Button)window.FindName("Start");
                    Assert((string)scanButton.Content == "Scan accounts", "the scan button keeps its label for a full name");
                    scanButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Until(() => scanButton.IsEnabled && checks.Text == "9 / 9");
                    Assert(tabs.SelectedItem == window.FindName("AccountsTab") && opened.Count == 4,
                        "the scan button checks catalog sites without triggering Web Mentions");
                    var filter = (ComboBox)window.FindName("Filter");
                    filter.SelectedIndex = 3;
                    var scannedTerms = ((ListBox)window.FindName("ResultsList")).Items.Cast<Result>().Select(result => result.Term);
                    Assert(scannedTerms.ToHashSet().SetEquals(fullName.Split(' ')), "the account scan checks each part of the name");
                    filter.SelectedIndex = 0;
                    tabs.SelectedItem = window.FindName("MentionsTab");
                    await Until(() => opened.Count == 5);
                    Assert(opened.Count == 5 && opened.ToArray()[4] == PublicSearch.CreateUrl(fullName),
                        "one exact full-name request is sent");
                    var googleButton = (Button)window.FindName("GoogleSearch");
                    Assert(googleButton.IsEnabled && (string)googleButton.Content == "Search Google", "Google is available for the selected name");
                    if (liveGoogle)
                    {
                        googleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        var googleView = (GoogleResultsView)window.FindName("GoogleResults");
                        var page = (Microsoft.Web.WebView2.Wpf.WebView2)googleView.FindName("Page");
                        using var googleTimeout = new CancellationTokenSource(15000);
                        while (page.Visibility != Visibility.Visible) await Task.Delay(50, googleTimeout.Token);
                        Assert(page.Source is { Host: "www.google.com" or "consent.google.com" }, "Google results loaded in Atlas");
                        Console.WriteLine($"Passed live Google navigation inside Atlas ({page.Source.Host}).");
                        ((Button)window.FindName("BingMentions")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert(googleView.Visibility == Visibility.Collapsed && cards.IsVisible, "Bing results return without a second request");
                    }
                    tabs.SelectedItem = window.FindName("DocumentsTab");
                    await Until(() => opened.Count == 6);
                    Assert(opened.ToArray()[5] == PublicSearch.CreateUrl(fullName, DocumentCategory.All[1]),
                        "document results keep the entire name and the chosen file type");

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
                    Console.WriteLine("Passed desktop entry chips, automatic native results, account progress, resizing, adult labels, filters, CSV and JSON exports, cancellation and history.");
                }
                catch (Exception ex) { failure = ex; }
                finally
                {
                    if (Environment.GetEnvironmentVariable("ATLAS_CHECKS_KEEP_OPEN") == "1")
                        ((TabControl)window.FindName("ResultsTabs")).SelectedItem = window.FindName("MentionsTab");
                    else window.Close();
                }
            };
            app.Run(window);
            if (failure is not null) throw failure;
        }
        finally
        {
            // WebView2 can briefly hold profile files after the WPF window closes.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    directory.Delete(recursive: true);
                    break;
                }
                catch (Exception ex) when (liveGoogle && attempt < 12 && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(250);
                }
            }
        }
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

    private sealed class ProfileServer(HttpClient? liveClient = null) : HttpMessageHandler
    {
        private int controls;
        public int ControlCount => controls;
        public ConcurrentQueue<Uri> FeedRequests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            if (url.Host == "www.bing.com")
            {
                Assert(url.Query.StartsWith("?format=rss&q=", StringComparison.Ordinal), "the search uses the structured RSS feed");
                FeedRequests.Enqueue(url);
                if (liveClient is not null)
                    return await liveClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
                return Response(200, """
                    <rss version="2.0"><channel>
                      <copyright>Bing results for personal use</copyright>
                      <item><title>First result</title><link>https://example.test/one</link><description>A &lt;b&gt;useful&lt;/b&gt; snippet.</description></item>
                      <item><title>Second result</title><link>https://example.org/two</link></item>
                      <item><title>Invalid link</title><link>file:///C:/test.txt</link></item>
                    </channel></rss>
                    """);
            }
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
