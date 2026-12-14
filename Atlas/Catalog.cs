using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;

namespace Atlas;

internal sealed record Site(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("cat")] string Category,
    [property: JsonPropertyName("uri_check")] string Address,
    [property: JsonPropertyName("e_code")] int ExistsCode = 0,
    [property: JsonPropertyName("e_string")] string? ExistsText = null,
    [property: JsonPropertyName("m_code")] int MissingCode = 0,
    [property: JsonPropertyName("m_string")] string? MissingText = null,
    [property: JsonPropertyName("uri_pretty")] string? Profile = null,
    [property: JsonPropertyName("strip_bad_char")] string? Strip = null,
    [property: JsonPropertyName("headers")] Dictionary<string, string>? Headers = null,
    [property: JsonPropertyName("post_body")] string? Post = null,
    [property: JsonPropertyName("valid")] bool? Valid = null)
{
    public bool HasSignature => ExistsCode > 0 && MissingCode > 0 && !string.IsNullOrEmpty(ExistsText);
    public bool IsAvailable => Valid != false && Category != "archived"
        && (Address + Post).Contains("{account}") && (HasSignature || ExistsCode == 0);
    public string Adjust(string term) => Strip is null ? term : string.Concat(term.Where(c => !Strip.Contains(c)));
}

internal static class Catalog
{
    private sealed record Database([property: JsonPropertyName("sites")] Site[] Sites);

    public static IReadOnlyList<Site> Load()
    {
        using var rules = Open("sites.json");
        var data = JsonSerializer.Deserialize<Database>(rules) ?? throw new InvalidDataException("Invalid site catalog.");
        var sites = data.Sites.ToList();
        var names = sites.Select(site => site.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var csv = new TextFieldParser(Open("catalog.csv"));
        csv.SetDelimiters(",");
        csv.ReadFields();
        while (csv.ReadFields() is { Length: 3 } row)
            if (names.Add(row[0])) sites.Add(new Site(row[0], row[1], row[2]));
        return sites;
    }

    private static Stream Open(string name) =>
        typeof(Catalog).Assembly.GetManifestResourceStream("Atlas.Data." + name)
        ?? throw new InvalidDataException($"Missing catalog resource {name}.");
}

internal sealed record SearchTerms(string[] Usernames, string[] Emails, int Skipped)
{
    private static readonly Regex Username = new(@"\A[A-Za-z0-9._-]{3,64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Email = new(@"\A[^@\s\p{C}"",;“”]+@[^@\s\p{C}"",;“”]+\.[^@\s\p{C}"",;“”]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex FullName = new(
        @"\A[\p{L}][\p{L}\p{M}.'’\p{Pd}]*(?: [\p{L}][\p{L}\p{M}.'’\p{Pd}]*)+\z",
        RegexOptions.CultureInvariant);

    public static IEnumerable<string> Split(string input) =>
        input.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize).Where(value => value.Length > 0);

    private static string Normalize(string part)
    {
        var term = part.Trim();
        if (term.Length >= 2 && ((term[0] == '"' && term[^1] == '"') || (term[0] == '“' && term[^1] == '”')))
            term = term[1..^1].Trim();
        return Regex.Replace(term, @"\s+", " ");
    }

    public static bool IsEntry(string text) => IsAccountEntry(text) || (text.Length <= 120 && FullName.IsMatch(text));

    public static bool IsAccountEntry(string text) => IsUsername(text) || IsEmail(text);

    private static bool IsEmail(string text) => text.Length <= 254 && Email.IsMatch(text);

    public static SearchTerms Parse(IEnumerable<string> entries)
    {
        var usernames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;
        foreach (var token in entries)
        {
            if (IsEmail(token))
            {
                emails.Add(token);
                var local = token[..token.IndexOf('@')];
                if (IsUsername(local)) usernames.Add(local);
            }
            else if (IsUsername(token)) usernames.Add(token);
            else skipped++;
        }
        return new(usernames.ToArray(), emails.ToArray(), skipped);
    }

    private static bool IsUsername(string text) => Username.IsMatch(text) && text.Trim('.').Length > 0;
}
