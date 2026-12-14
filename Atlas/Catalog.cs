using System.Text.RegularExpressions;

namespace Atlas;

internal sealed record Site(
    string Name, string Category, string Address, int ExistsCode = 0, string? ExistsText = null,
    int MissingCode = 0, string? MissingText = null, string? Profile = null, string? Strip = null,
    Dictionary<string, string>? Headers = null, string? Post = null)
{
    public bool HasSignature => ExistsCode > 0 && MissingCode > 0 && !string.IsNullOrEmpty(ExistsText);
    public bool IsAvailable => (Address + Post).Contains("{account}") && (HasSignature || ExistsCode == 0);
    public string Adjust(string term) => Strip is null ? term : string.Concat(term.Where(c => !Strip.Contains(c)));
}

internal static class Catalog
{
    public static IReadOnlyList<Site> Load() =>
    [
        new("GitHub", "coding", "https://api.github.com/users/{account}", 200, "\"login\"", 404,
            Profile: "https://github.com/{account}"),
        new("GitLab", "coding", "https://gitlab.com/api/v4/users?username={account}", 200, "\"username\"", 200,
            "[]", "https://gitlab.com/{account}"),
        new("Bluesky", "social", "https://bsky.app/profile/{account}"),
        new("Codeberg", "coding", "https://codeberg.org/{account}"),
        new("DEV", "coding", "https://dev.to/{account}"),
        new("Docker Hub", "coding", "https://hub.docker.com/u/{account}"),
        new("Hugging Face", "coding", "https://huggingface.co/{account}"),
        new("Keybase", "tech", "https://keybase.io/{account}"),
        new("Letterboxd", "film", "https://letterboxd.com/{account}/"),
        new("Medium", "blog", "https://medium.com/@{account}"),
        new("npm", "coding", "https://www.npmjs.com/~{account}"),
        new("PyPI", "coding", "https://pypi.org/user/{account}/"),
        new("Reddit", "social", "https://www.reddit.com/user/{account}/"),
        new("SoundCloud", "music", "https://soundcloud.com/{account}"),
        new("Twitch", "gaming", "https://www.twitch.tv/{account}"),
        new("Vimeo", "video", "https://vimeo.com/{account}"),
        new("YouTube", "video", "https://www.youtube.com/@{account}")
    ];
}

internal sealed record SearchTerms(string[] Usernames, string[] Emails, int Skipped)
{
    private static readonly Regex Username = new(@"\A[A-Za-z0-9._-]{3,64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Email = new(@"\A[^@\s\p{C}"",;“”]+@[^@\s\p{C}"",;“”]+\.[^@\s\p{C}"",;“”]+\z", RegexOptions.CultureInvariant);

    public static IEnumerable<string> Split(string input) =>
        Regex.Split(input.Trim(), @"[,;\s]+").Where(value => value.Length > 0);

    public static bool IsEntry(string text) => IsUsername(text) || IsEmail(text);

    private static bool IsEmail(string text) => text.Length <= 254 && Email.IsMatch(text);

    public static SearchTerms Parse(string input)
    {
        var usernames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;
        foreach (var token in Split(input))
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
