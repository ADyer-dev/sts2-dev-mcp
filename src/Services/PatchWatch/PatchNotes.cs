using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sts2DevMcp.Services.PatchWatch;

/// <summary>
/// The game's official announcements from the public Steam news API (no key, no account). Only the developer's own
/// feed (<c>steam_community_announcements</c>) counts; press coverage is dropped.
/// </summary>
public static partial class SteamNews
{
    private const string Feed = "steam_community_announcements";

    [GeneratedRegex(@"\[/?[a-zA-Z*][^\]]*\]")]
    private static partial Regex BbCodeRegex();

    /// <summary>Fetches the newest announcements; network or parse failures throw so the caller can turn them into a warning.</summary>
    public static async Task<List<PatchNote>> FetchAsync(HttpClient http, int appId, int count, CancellationToken ct)
    {
        var url = $"https://api.steampowered.com/ISteamNews/GetNewsForApp/v2/?appid={appId}&count={count}&maxlength=0&format=json";
        using var response = await http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        return Parse(await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>Parses a GetNewsForApp v2 response.</summary>
    public static List<PatchNote> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var notes = new List<PatchNote>();
        if (!doc.RootElement.TryGetProperty("appnews", out var news) || !news.TryGetProperty("newsitems", out var items)) return notes;
        foreach (var item in items.EnumerateArray())
        {
            if (Str(item, "feedname") != Feed) continue;
            var date = item.TryGetProperty("date", out var d) && d.TryGetInt64(out var unix) ? DateTimeOffset.FromUnixTimeSeconds(unix) : DateTimeOffset.MinValue;
            var contents = BbCodeRegex().Replace(Str(item, "contents"), " ");
            notes.Add(new PatchNote(Str(item, "gid"), Str(item, "title"), Str(item, "url"), date, Regex.Replace(contents, @"[ \t]+", " ")));
        }
        return notes;
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}

/// <summary>
/// Matches type names against patch note text by their display form (<c>WhittlingKnife</c> -> "Whittling Knife").
/// Class names usually equal the english name without spaces and punctuation; a renamed display name is missed, never
/// guessed.
/// </summary>
public static partial class PatchNotesMatcher
{
    private const int SnippetRadius = 100;

    [GeneratedRegex(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex WordBoundaryRegex();

    /// <summary>PascalCase split into words.</summary>
    public static string DisplayName(string typeName) => WordBoundaryRegex().Replace(typeName, " ");

    /// <summary>
    /// The newest note naming the type (whole words, apostrophes ignored), as at most one mention. Multi-word names
    /// match case-insensitively; a single-word name must be capitalized as written and at least six letters long,
    /// since short or common words ("Sai", "Modded") turn up in ordinary prose.
    /// </summary>
    public static PatchNoteMention[] Mentions(string typeName, IEnumerable<PatchNote> notes)
    {
        var words = DisplayName(typeName).Split(' ');
        var single = words.Length == 1;
        if (single && typeName.Length < 6) return [];
        var pattern = @"\b" + string.Join(@"['’]?s?\s+", words.Select(Regex.Escape)) + @"\b";
        var options = single ? RegexOptions.None : RegexOptions.IgnoreCase;
        foreach (var note in notes.OrderByDescending(n => n.Date))
        {
            var m = Regex.Match(note.Contents, pattern, options);
            if (!m.Success) continue;
            var start = Math.Max(0, m.Index - SnippetRadius);
            var end = Math.Min(note.Contents.Length, m.Index + m.Length + SnippetRadius);
            return [new PatchNoteMention(note.Title, note.Url, note.Contents[start..end].Replace('\n', ' ').Trim())];
        }
        return [];
    }
}
