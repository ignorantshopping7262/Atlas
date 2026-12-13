using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Atlas;

internal enum Verdict { Verified, Uncertain, Unreliable, Failed, NoEvidence, NotFound }

internal sealed record Result(string Site, string Category, string Term, Verdict Verdict, string Detail, string? Url = null)
{
    public bool IsAdult => Category.Contains("NSFW", StringComparison.OrdinalIgnoreCase);
    public string Status => Verdict switch
    {
        Verdict.NotFound => "Not found",
        Verdict.NoEvidence => "No evidence",
        _ => Verdict.ToString()
    };
    public bool NeedsReview => Verdict is Verdict.Uncertain or Verdict.Unreliable;
    public bool HasLink => !string.IsNullOrEmpty(Url);
}

internal sealed class SearchEngine
{
    private const int MaxBodyBytes = 768 * 1024;
    private static readonly Regex Challenge = new(
        @"<title>\s*Just a moment|cf-chl-|Attention Required! \| Cloudflare|Checking your browser|ddos-guard|Enable JavaScript and cookies to continue",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> CatalogHeaders = new(StringComparer.OrdinalIgnoreCase)
        { "Accept", "Accept-Language", "Cache-Control", "Origin", "Referer" };
    private readonly HttpClient client;

    public SearchEngine(HttpClient client) => this.client = client;

    public static HttpClient CreateClient()
    {
        var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            MaxConnectionsPerServer = 2,
            PooledConnectionLifetime = TimeSpan.FromMinutes(3)
        }) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Atlas/1.0");
        http.DefaultRequestHeaders.Accept.ParseAdd("text/html, application/json, */*;q=0.8");
        return http;
    }

    public Task ScanAsync(IReadOnlyList<Site> sites, SearchTerms terms, TimeSpan timeout,
        Action<Result> completed, CancellationToken token)
    {
        var jobs = terms.Emails.Select(email => (Site: (Site?)null, Term: email))
            .Concat(terms.Usernames.SelectMany(name => sites.Select(site => (Site: (Site?)site, Term: name))));
        return Parallel.ForEachAsync(jobs, new ParallelOptions { MaxDegreeOfParallelism = 48, CancellationToken = token },
            async (job, stop) =>
            {
                var result = job.Site is { } site
                    ? await CheckAsync(site, job.Term, timeout, stop).ConfigureAwait(false)
                    : await CheckAvatarAsync(job.Term, timeout, stop).ConfigureAwait(false);
                completed(result);
            });
    }

    internal async Task<Result> CheckAsync(Site site, string term, TimeSpan timeout, CancellationToken token)
    {
        var account = site.Adjust(term);
        Result Make(Verdict verdict, string detail, string? url = null) =>
            new(site.Name, site.Category, term, verdict, detail, url);

        if (account.Length == 0)
            return Make(Verdict.NoEvidence, "This site does not support the characters in the username.");
        var page = await ReadAsync(site, account, timeout, token).ConfigureAwait(false);
        var state = Classify(site, page);
        if (state == PageState.Missing) return Make(Verdict.NotFound, $"No match · HTTP {page.Code}");
        if (state == PageState.Unavailable) return Make(Verdict.Failed, Describe(page));
        if (state != PageState.Exists) return Make(Verdict.NoEvidence, $"No profile signature matched · HTTP {page.Code}");

        var profile = site.Profile ?? (site.Post is null ? site.Address : null);
        var url = profile is null ? null : Expand(profile, account)?.AbsoluteUri;
        if (page.Hops > 0 && !Uri.UnescapeDataString(page.Final!.PathAndQuery).Contains(account, StringComparison.OrdinalIgnoreCase))
            return Make(Verdict.Uncertain, "The profile redirected to a URL without the username.", url);

        var missing = "q" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        missing = missing[..Math.Clamp(account.Length, 5, 64)];
        if (string.Equals(missing, account, StringComparison.OrdinalIgnoreCase)) missing = "x" + missing[1..];
        var control = await ReadAsync(site, missing, timeout, token).ConfigureAwait(false);
        var controlState = Classify(site, control);
        if (controlState == PageState.Exists)
            return Make(Verdict.Unreliable, "A random username returned the same profile signature.");
        if (controlState != PageState.Missing)
            return Make(Verdict.Uncertain, $"The random control was inconclusive · {Describe(control)}", url);

        if (!ContainsAccount(WebUtility.HtmlDecode(page.Body), account))
            return Make(Verdict.Uncertain, "The response matched the site rule, but did not show the exact username.", url);
        if (!site.HasSignature)
            return Make(Verdict.Uncertain, "The page shows the username and the control was missing. This site has no verification signature.", url);
        return Make(Verdict.Verified, $"HTTP {page.Code} · Profile signature and username confirmed · Random control missing", url);
    }

    private static bool ContainsAccount(string body, string account) => Regex.IsMatch(body,
        $@"(?<![\p{{L}}\p{{N}}_\-]){Regex.Escape(account)}(?![\p{{L}}\p{{N}}_\-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private async Task<Result> CheckAvatarAsync(string email, TimeSpan timeout, CancellationToken token)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant()))).ToLowerInvariant();
        var url = "https://gravatar.com/avatar/" + hash;
        var site = new Site("Gravatar", "email", url + "?d=404");
        var page = await ReadAsync(site, hash, timeout, token, avatar: true).ConfigureAwait(false);
        return (page.Code, page.Error, page.MediaType) switch
        {
            (200, null, { } type) when type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                => new("Gravatar", "email", email, Verdict.Verified, "Gravatar returned an avatar for this email hash.", url),
            (404, null, _) => new("Gravatar", "email", email, Verdict.NotFound, "No public avatar was returned."),
            _ => new("Gravatar", "email", email, Verdict.Failed, Describe(page))
        };
    }

    private static Uri? Expand(string address, string account) =>
        Uri.TryCreate(address.Replace("{account}", Uri.EscapeDataString(account)), UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 ? uri : null;

    private async Task<Page> ReadAsync(Site site, string account, TimeSpan timeout, CancellationToken token, bool avatar = false)
    {
        var original = Expand(site.Address, account);
        if (original is null) return new(0, "", null, 0, "Invalid profile address");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var stop = deadline.Token;
        var next = original;
        var hops = 0;
        try
        {
            while (true)
            {
                using var request = new HttpRequestMessage(hops == 0 && site.Post is not null ? HttpMethod.Post : HttpMethod.Get, next);
                if (hops == 0 && site.Headers is { } headers)
                    foreach (var (key, value) in headers)
                        if (CatalogHeaders.Contains(key)) request.Headers.TryAddWithoutValidation(key, value);

                if (request.Method == HttpMethod.Post)
                {
                    request.Content = new StringContent(site.Post!.Replace("{account}", account), Encoding.UTF8);
                    request.Content.Headers.Remove("Content-Type");
                    request.Content.Headers.TryAddWithoutValidation("Content-Type",
                        site.Headers?.GetValueOrDefault("Content-Type") ?? "application/x-www-form-urlencoded");
                }

                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false);
                var code = (int)response.StatusCode;
                if (code is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    if (hops == 0 && (code == site.ExistsCode || code == site.MissingCode))
                        return new(code, "", next, hops);
                    var destination = new Uri(next, location);
                    if (hops >= 5 || destination.Scheme is not ("http" or "https") || destination.UserInfo.Length != 0
                        || (next.Scheme == "https" && destination.Scheme != "https")
                        || !SameSite(original.IdnHost, destination.IdnHost))
                        return new(code, "", next, hops, "Redirect outside the profile site or redirect limit reached");
                    next = destination;
                    hops++;
                    continue;
                }

                var type = response.Content.Headers.ContentType?.MediaType;
                if (avatar || code is 401 or 429) return new(code, "", next, hops, MediaType: type);
                await using var stream = await response.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
                var bytes = ArrayPool<byte>.Shared.Rent(MaxBodyBytes);
                try
                {
                    var count = 0;
                    while (count < MaxBodyBytes)
                    {
                        var read = await stream.ReadAsync(bytes.AsMemory(count, MaxBodyBytes - count), stop).ConfigureAwait(false);
                        if (read == 0) break;
                        count += read;
                    }
                    var charset = response.Content.Headers.ContentType?.CharSet?.Trim('"');
                    Encoding encoding = Encoding.UTF8;
                    if (!string.IsNullOrEmpty(charset))
                    {
                        try { encoding = Encoding.GetEncoding(charset); }
                        catch (ArgumentException) { }
                    }
                    return new(code, encoding.GetString(bytes, 0, count), next, hops, MediaType: type);
                }
                finally { ArrayPool<byte>.Shared.Return(bytes); }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(0, "", next, hops, "Request timed out");
        }
        catch (HttpRequestException ex) when (!token.IsCancellationRequested)
        {
            var reason = ex.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "DNS lookup failed",
                HttpRequestError.SecureConnectionError => "TLS connection failed",
                HttpRequestError.ConnectionError => "Connection failed",
                _ => "HTTP request failed"
            };
            return new(0, "", next, hops, reason);
        }
        catch (IOException) when (!token.IsCancellationRequested)
        {
            return new(0, "", next, hops, "Connection closed while reading");
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException)
        {
            return new(0, "", next, hops, "Invalid site request or response");
        }
    }

    private static bool SameSite(string origin, string next)
    {
        static string WithoutWww(string host) => host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
        return string.Equals(WithoutWww(origin), WithoutWww(next), StringComparison.OrdinalIgnoreCase);
    }

    private enum PageState { Exists, Missing, Other, Unavailable }
    private sealed record Page(int Code, string Body, Uri? Final, int Hops, string? Error = null, string? MediaType = null);

    private static PageState Classify(Site site, Page page)
    {
        if (page.Error is not null || page.Code is 401 or 403 or 429 || Challenge.IsMatch(page.Body))
            return PageState.Unavailable;
        if (!string.IsNullOrEmpty(site.MissingText) && page.Body.Contains(site.MissingText, StringComparison.Ordinal))
            return PageState.Missing;
        if (site.HasSignature && page.Code == site.ExistsCode && page.Body.Contains(site.ExistsText!, StringComparison.Ordinal))
            return PageState.Exists;
        if (page.Code is 404 or 410 || (site.MissingCode != site.ExistsCode && page.Code == site.MissingCode))
            return PageState.Missing;
        if (page.Code >= 500) return PageState.Unavailable;
        return !site.HasSignature && page.Code is >= 200 and < 300 ? PageState.Exists : PageState.Other;
    }

    private static string Describe(Page page) => page.Error ?? (page.Code switch
    {
        429 => "Rate limited · HTTP 429",
        401 or 403 => $"Access denied · HTTP {page.Code}",
        _ when Challenge.IsMatch(page.Body) => "Browser challenge",
        >= 500 => $"Server error · HTTP {page.Code}",
        _ => $"HTTP {page.Code}"
    });
}
