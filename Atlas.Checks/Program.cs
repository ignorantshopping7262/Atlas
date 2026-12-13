using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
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
        Assert(catalog.Count(site => site.IsAvailable) == 682, "enabled catalog including adult sites");
        Assert(catalog.Count(site => site.IsAvailable && !site.IsAdult) == 643, "default catalog excludes adult sites");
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
            var window = new MainWindow([Rule("profile"), Rule("delayed"), Rule("rate")], client, directory.FullName)
                { Title = "Atlas — controlled QA" };
            Exception? failure = null;
            window.Loaded += async (_, _) =>
            {
                try
                {
                    var query = (TextBox)window.FindName("Query");
                    var label = (TextBlock)window.FindName("ProgressLabel");
                    var fill = (Border)window.FindName("ProgressFill");
                    query.Text = Account;
                    var first = window.StartSearch();
                    await Until(() => fill.ActualWidth > 0 && ((TextBlock)window.FindName("Percent")).Text == "66%");
                    var initialWidth = fill.ActualWidth;
                    await Until(() => fill.ActualWidth > initialWidth);
                    window.Width = 810;
                    await Until(() => window.ActualWidth < 830);
                    Assert(label.Text.Contains("remaining"), "slow check communicates active progress");
                    await first;
                    Assert(label.Text == "Search complete" && ((TextBlock)window.FindName("Percent")).Text == "100%", "completion progress");
                    Assert(((TextBlock)window.FindName("Verified")).Text == "2", "verified counter");
                    var list = (ListBox)window.FindName("ResultsList");
                    Assert(list.Items.Count == 2, "matches filter");
                    ((ComboBox)window.FindName("Filter")).SelectedIndex = 3;
                    Assert(list.Items.Count == 3, "all checks filter");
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
                    await Until(() => ((TextBlock)window.FindName("Percent")).Text == "66%");
                    ((Button)window.FindName("Cancel")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await second;
                    Assert(label.Text == "Search cancelled" && ((TextBlock)window.FindName("Percent")).Text == "66%", "cancel keeps partial progress");
                    Assert(((Button)window.FindName("Start")).IsEnabled && File.Exists(Path.Combine(directory.FullName, "history.json")), "retry and local history");
                    Console.WriteLine("Passed desktop progress animation, resizing during scan, counters, filters, CSV and JSON exports, partial cancellation and local history.");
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
