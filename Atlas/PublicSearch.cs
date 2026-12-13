namespace Atlas;

internal enum SearchProvider { Google, Bing }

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
    public static Uri CreateUrl(string term, SearchProvider provider, DocumentCategory? category = null)
    {
        if (!SearchTerms.IsEntry(term)) throw new ArgumentException("Expected a username or email.", nameof(term));
        var phrase = $"\"{term}\"";
        if (category is not null)
        {
            var types = string.Join(" OR ", category.Extensions.Select(extension => "filetype:" + extension));
            phrase += category.Extensions.Length == 1 ? $" {types}" : $" ({types})";
        }

        var address = provider == SearchProvider.Google ? "https://www.google.com/search?q=" : "https://www.bing.com/search?q=";
        return new Uri(address + Uri.EscapeDataString(phrase));
    }
}
