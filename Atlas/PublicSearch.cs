using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Atlas;

internal sealed record DocumentCategory(string Name, string Formats, string[] Extensions)
{
    public static IReadOnlyList<DocumentCategory> All { get; } =
    [
        new("All documents", "Common document and source file formats", ["pdf", "docx", "xlsx", "pptx", "txt", "odt", "csv", "py"]),
        new("PDF", "PDF", ["pdf"]),
        new("Spreadsheets", "XLSX, XLS, CSV, ODS", ["xlsx", "xls", "csv", "ods"]),
        new("Word documents", "DOCX, DOC, ODT, RTF", ["docx", "doc", "odt", "rtf"]),
        new("Presentations", "PPTX, PPT, ODP", ["pptx", "ppt", "odp"]),
        new("Text files", "TXT, MD, LOG", ["txt", "md", "log"]),
        new("Source code", "PY, JS, TS, CS, JAVA, CPP, GO, RS", ["py", "js", "ts", "cs", "java", "cpp", "go", "rs"])
    ];
}

internal static class PublicSearch
{
    public sealed record FeedResult(string Title, string Description, Uri Link)
    {
        public string Site => Link.IdnHost;
    }

    public sealed record Feed(IReadOnlyList<FeedResult> Results, string? Copyright);

    public static Uri CreateUrl(string term, DocumentCategory? category = null)
    {
        var phrase = QuoteEntry(term);
        if (category is not null)
        {
            var types = string.Join(" OR ", category.Extensions.Select(extension => "filetype:" + extension));
            phrase += category.Extensions.Length == 1 ? $" {types}" : $" ({types})";
        }

        return new Uri("https://www.bing.com/search?format=rss&q=" + Uri.EscapeDataString(phrase));
    }

    public static Uri CreateGoogleUrl(string term) =>
        new("https://www.google.com/search?q=" + Uri.EscapeDataString(QuoteEntry(term)));

    private static string QuoteEntry(string term)
    {
        if (!SearchTerms.IsEntry(term)) throw new ArgumentException("Expected a name, username or email.", nameof(term));
        return $"\"{term}\"";
    }

    public static async Task<Feed> FetchAsync(HttpClient client, Uri feed, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, feed);
        request.Headers.Accept.ParseAdd("application/rss+xml, application/xml;q=0.9, text/xml;q=0.9");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 1024 * 1024
        });
        var xml = await XDocument.LoadAsync(reader, LoadOptions.None, token).ConfigureAwait(false);
        var channel = xml.Element("rss")?.Element("channel") ?? throw new InvalidDataException("Expected an RSS search feed.");
        var results = new List<FeedResult>();
        foreach (var item in channel.Elements("item"))
        {
            var title = PlainText(item.Element("title")?.Value);
            if (title.Length != 0 && TryResultAddress(item.Element("link")?.Value, out var link))
                results.Add(new FeedResult(title, PlainText(item.Element("description")?.Value), link));
        }
        return new Feed(results, channel.Element("copyright")?.Value);
    }

    public static bool TryResultAddress(string? value, out Uri address)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var candidate) && candidate.Scheme is "http" or "https"
            && candidate.UserInfo.Length == 0 && candidate.HostNameType == UriHostNameType.Dns && candidate.Host.Contains('.')
            && !candidate.IsLoopback && !candidate.IdnHost.TrimEnd('.').EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            && !candidate.IdnHost.TrimEnd('.').EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            address = candidate;
            return true;
        }
        address = null!;
        return false;
    }

    private static string PlainText(string? value)
    {
        if (value is null) return "";
        var text = WebUtility.HtmlDecode(value);
        return Regex.Replace(Regex.Replace(text, @"</?[A-Za-z][^<>]*>", ""), @"\s+", " ").Trim();
    }
}
