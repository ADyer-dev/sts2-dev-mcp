using ModelContextProtocol;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using Sts2DevMcp.Services;

namespace Sts2DevMcp.Tools;

/// <summary>One friction-log entry; stored as a single JSON line so appends never conflict.</summary>
public sealed record FrictionEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("ts")] string Timestamp,
    [property: JsonPropertyName("repo")] string? Repo,
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("workaround")] string? Workaround,
    [property: JsonPropertyName("suggestedFix")] string? SuggestedFix,
    [property: JsonPropertyName("status")] string Status);

/// <summary>A heading-delimited slice of a guide chapter.</summary>
public sealed record GuideSection(string File, string Heading, string Markdown, string[] Headings);

/// <summary>One search hit inside the guide.</summary>
public sealed record GuideHit(string File, int Line, string Heading, string Snippet);

/// <summary>
/// Friction capture and guide lookup. Friction goes to <c>.claude/friction-log.jsonl</c> at the workspace root
/// (machine view); the curated table in the boilerplate's docs/friction-log.md is promoted from it by hand.
/// </summary>
[McpServerToolType]
public static class KnowledgeTools
{
    private static readonly string[] Categories = ["env", "reference", "scaffold", "build", "run", "other"];
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    [McpServerTool(Name = "knowledge_record_friction"), Description(
        "Record a modding pain point in the shared friction log before working around it. Use whenever a step needed " +
        "undocumented knowledge, a manual decompile, a guess, or a retry. Returns the new entry id.")]
    public static FrictionEntry RecordFriction(
        Workspace ws,
        [Description("Short title, e.g. 'needed NMapDrawingInput signature'")] string title,
        [Description("One of: env, reference, scaffold, build, run, other")] string category,
        [Description("What happened and what knowledge was missing")] string description,
        [Description("Mod repo folder name this happened in, if any")] string? repo = null,
        [Description("What you did to get past it")] string? workaround = null,
        [Description("What tool, doc or default would have prevented it")] string? suggestedFix = null)
    {
        category = category.Trim().ToLowerInvariant();
        if (!Categories.Contains(category))
            throw new McpException($"category must be one of {string.Join(", ", Categories)}");
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(description))
            throw new McpException("title and description are required");

        var now = DateTimeOffset.UtcNow;
        var entry = new FrictionEntry(
            Id: now.ToString("yyyyMMddTHHmmssfff") + "Z",
            Timestamp: now.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            Repo: repo, Category: category, Title: title.Trim(), Description: description.Trim(),
            Workaround: workaround, SuggestedFix: suggestedFix, Status: "open");

        Directory.CreateDirectory(Path.GetDirectoryName(ws.FrictionLogPath)!);
        File.AppendAllText(ws.FrictionLogPath, JsonSerializer.Serialize(entry, Json) + "\n");
        return entry;
    }

    [McpServerTool(Name = "knowledge_list_friction"), Description(
        "List friction-log entries, newest first. Filter by category and/or unresolved status.")]
    public static FrictionEntry[] ListFriction(
        Workspace ws,
        [Description("Only this category (env, reference, scaffold, build, run, other)")] string? category = null,
        [Description("Only entries whose status is 'open'")] bool unresolvedOnly = false,
        [Description("Maximum entries to return")] int limit = 50)
    {
        if (!File.Exists(ws.FrictionLogPath)) return [];
        var entries = new List<FrictionEntry>();
        foreach (var line in File.ReadLines(ws.FrictionLogPath))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try { if (JsonSerializer.Deserialize<FrictionEntry>(line) is { } e) entries.Add(e); }
            catch { /* skip a malformed line rather than fail the whole list */ }
        }
        IEnumerable<FrictionEntry> q = entries;
        if (!string.IsNullOrWhiteSpace(category)) q = q.Where(e => e.Category.Equals(category.Trim(), StringComparison.OrdinalIgnoreCase));
        if (unresolvedOnly) q = q.Where(e => e.Status == "open");
        return q.Reverse().Take(Math.Max(1, limit)).ToArray();
    }

    [McpServerTool(Name = "knowledge_get_guide_section"), Description(
        "Return one section of the boilerplate guide instead of a whole chapter. docFile is the chapter number " +
        "('01'..'11') or file name; heading is matched case-insensitively against '##'/'###' lines. Without a heading, " +
        "returns the chapter's intro plus its heading list.")]
    public static GuideSection GetGuideSection(
        Workspace ws,
        [Description("Chapter number like '06' or a file name like '06-api-cheatsheet.md'")] string docFile,
        [Description("Heading text or a unique fragment of it")] string? heading = null)
    {
        var file = ResolveDoc(ws, docFile);
        var lines = File.ReadAllLines(file);
        var headings = lines.Where(l => Regex.IsMatch(l, @"^#{1,4}\s")).ToArray();

        if (string.IsNullOrWhiteSpace(heading))
        {
            var firstHeading = Array.FindIndex(lines, 1, l => Regex.IsMatch(l, @"^#{2,4}\s"));
            var intro = string.Join('\n', firstHeading < 0 ? lines : lines.Take(firstHeading));
            return new GuideSection(Path.GetFileName(file), lines.FirstOrDefault(l => l.StartsWith("# ")) ?? "", intro, headings);
        }

        var start = Array.FindIndex(lines, l => Regex.IsMatch(l, @"^#{2,4}\s") && l.Contains(heading, StringComparison.OrdinalIgnoreCase));
        if (start < 0) throw new McpException($"No heading containing '{heading}' in {Path.GetFileName(file)}. Headings: {string.Join(" | ", headings)}");
        var level = lines[start].TakeWhile(c => c == '#').Count();
        var end = start + 1;
        while (end < lines.Length && !(Regex.IsMatch(lines[end], @"^#{1,4}\s") && lines[end].TakeWhile(c => c == '#').Count() <= level)) end++;
        return new GuideSection(Path.GetFileName(file), lines[start], string.Join('\n', lines[start..end]), headings);
    }

    [McpServerTool(Name = "knowledge_search_guides"), Description(
        "Search every chapter of the boilerplate guide (docs/*.md and README.md) for a regex or phrase; returns file, " +
        "line, nearest heading and a snippet.")]
    public static GuideHit[] SearchGuides(
        Workspace ws,
        [Description("Regex or plain phrase, case-insensitive")] string query,
        [Description("Maximum hits")] int limit = 30)
    {
        Regex re;
        try { re = new Regex(query, RegexOptions.IgnoreCase); }
        catch { re = new Regex(Regex.Escape(query), RegexOptions.IgnoreCase); }

        var files = Directory.Exists(ws.DocsDir) ? Directory.GetFiles(ws.DocsDir, "*.md").OrderBy(f => f).ToList() : [];
        var readme = Path.Combine(ws.BoilerplateDir, "README.md");
        if (File.Exists(readme)) files.Add(readme);

        var hits = new List<GuideHit>();
        foreach (var file in files)
        {
            var heading = "";
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length && hits.Count < limit; i++)
            {
                if (Regex.IsMatch(lines[i], @"^#{1,4}\s")) heading = lines[i].TrimStart('#').Trim();
                if (!re.IsMatch(lines[i])) continue;
                var snippet = lines[i].Trim();
                if (snippet.Length > 240) snippet = snippet[..240] + "...";
                hits.Add(new GuideHit(Path.GetRelativePath(ws.BoilerplateDir, file), i + 1, heading, snippet));
            }
            if (hits.Count >= limit) break;
        }
        return hits.ToArray();
    }

    private static string ResolveDoc(Workspace ws, string docFile)
    {
        docFile = docFile.Trim();
        var direct = Path.Combine(ws.DocsDir, docFile);
        if (File.Exists(direct)) return direct;
        var byNumber = Directory.Exists(ws.DocsDir)
            ? Directory.GetFiles(ws.DocsDir, $"{docFile.PadLeft(2, '0')}-*.md").FirstOrDefault()
            : null;
        if (byNumber is not null) return byNumber;
        if (docFile.Equals("README", StringComparison.OrdinalIgnoreCase) || docFile.Equals("README.md", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(ws.BoilerplateDir, "README.md");
        throw new McpException($"No guide chapter '{docFile}' in {ws.DocsDir}");
    }
}
