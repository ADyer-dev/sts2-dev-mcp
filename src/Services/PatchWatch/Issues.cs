using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace Sts2DevMcp.Services.PatchWatch;

/// <summary>A GitHub repository named by owner and name.</summary>
public sealed record GitHubRepo(string Owner, string Name)
{
    /// <summary>owner/name, the form gh's -R flag takes.</summary>
    public string Slug => $"{Owner}/{Name}";
}

/// <summary>Issue text for a finding, the dedup marker, and the remote and ownership checks that gate filing.</summary>
public static partial class IssueComposer
{
    [GeneratedRegex(@"github\.com[:/](?<owner>[A-Za-z0-9-]+)/(?<name>[A-Za-z0-9._-]+?)(?:\.git)?/?$")]
    private static partial Regex RemoteRegex();

    /// <summary>The GitHub repo of a remote url (https or ssh), or null for any other host.</summary>
    public static GitHubRepo? ParseRemote(string url)
    {
        var m = RemoteRegex().Match(url.Trim());
        return m.Success ? new GitHubRepo(m.Groups["owner"].Value, m.Groups["name"].Value) : null;
    }

    /// <summary>
    /// Issues go only to repos the active gh account owns. A mod repo whose origin points at someone else's repo (a
    /// fork's upstream, an organization) is never written to.
    /// </summary>
    public static bool OwnedBy(GitHubRepo repo, string login) => repo.Owner.Equals(login, StringComparison.OrdinalIgnoreCase);

    /// <summary>Hidden line in every issue body; finding ids are stable per game version, so the marker dedups filing.</summary>
    public static string Marker(string findingId) => $"<!-- sts2-dev-mcp:finding:{findingId} -->";

    /// <summary>Title and body for one finding. Plain bullets only, no headings or bold.</summary>
    public static (string Title, string Body) Compose(ModImpact impact, Finding f)
    {
        var to = $"{VersionTags.VersionOf(impact.ToTag)} ({(impact.Branch == ReferenceStatusProvider.MainBranch ? "live" : impact.Branch)})";
        var from = impact.FromTag is null ? "?" : VersionTags.VersionOf(impact.FromTag);
        var file = f.File.Length == 0 ? impact.ModId : Path.GetFileName(f.File);
        var title = f.Kind switch
        {
            FindingKinds.NewInEnumeratedNamespace => $"Game {to}: {f.NewTypes.Length} new {ShortNs(f.Namespace)} types to review for {file}",
            FindingKinds.ReferencedTypeRemoved => $"Game {to}: types referenced by {file} were removed",
            FindingKinds.HarmonyTargetChanged => $"Game {to}: harmony-patched methods in {file} changed",
            FindingKinds.ReferencedTypeChanged => $"Game {to}: {f.Types.Length} types used by {file} changed",
            FindingKinds.PatchNotesMention => $"Game {to}: patch notes mention types used by {file}",
            _ => $"Game {to}: {f.Kind} in {file}",
        };

        var body = new StringBuilder();
        body.AppendLine($"Game update {from} to {to} touches {(f.File.Length == 0 ? impact.ModId : f.File)}.");
        body.AppendLine();
        body.AppendLine($"- What changed: {f.Summary}");
        body.AppendLine($"- Suggested action: {f.Suggestion}");
        if (f.NewTypes.Length > 0)
        {
            body.AppendLine("- New types, most similar to existing entries first:");
            foreach (var n in f.NewTypes)
                body.AppendLine(n.SharedCommands.Length > 0
                    ? $"  - {n.TypeName}: awaits {string.Join(", ", n.SharedCommands)}, like {string.Join(", ", n.SharedWith.Take(5))}"
                    : $"  - {n.TypeName}: shares no game command with existing entries");
        }
        else if (f.Details.Length > 0)
        {
            body.AppendLine("- Details:");
            foreach (var d in f.Details) body.AppendLine($"  - {d}");
        }
        else if (f.Types.Length > 0)
        {
            body.AppendLine("- Types:");
            foreach (var t in f.Types) body.AppendLine($"  - {t}");
        }
        if (f.PatchNotes.Length > 0)
        {
            body.AppendLine("- Patch notes:");
            foreach (var n in f.PatchNotes.Take(5)) body.AppendLine($"  - {n.Title} ({n.Url}): {n.Snippet}");
        }
        body.AppendLine();
        body.AppendLine($"Filed by sts2-dev-mcp patch watch. Finding {f.Id}, kind {f.Kind}, severity {f.Severity}.");
        body.AppendLine(Marker(f.Id));
        return (title, body.ToString());
    }

    private static string ShortNs(string ns) => ns.Length == 0 ? "game" : ns[(ns.LastIndexOf('.') + 1)..];
}

/// <summary>Result of filing (or previewing) one finding.</summary>
public sealed record IssueOutcome(string FindingId, string Title, string Status, string? Url, string? Body);

/// <summary>
/// Files findings as GitHub issues through the gh cli, as the account gh is already logged in as. Never logs in,
/// never switches accounts, and refuses repos that account does not own. A finding already filed (marker found in an
/// issue with the label, or recorded locally) is reported as <c>exists</c> and not filed again.
/// </summary>
public static class IssueFiler
{
    /// <summary>Label put on every filed issue; created in the repo when missing.</summary>
    public const string DefaultLabel = "game-patch";

    /// <summary>
    /// Files <paramref name="findings"/> of <paramref name="impact"/>. With <paramref name="create"/> false nothing
    /// leaves the machine: every finding comes back as <c>preview</c> with its title and body.
    /// </summary>
    public static async Task<List<IssueOutcome>> FileAsync(Workspace ws, ModImpact impact, IReadOnlyList<Finding> findings,
        string label, bool create, CancellationToken ct)
    {
        if (impact.GitHubRepo is null || IssueComposer.ParseRemote("github.com/" + impact.GitHubRepo) is not { } repo)
            throw new McpException($"{impact.RepoPath} has no GitHub origin remote; issues cannot be filed for {impact.ModId}.");

        if (!create)
            return findings.Select(f => { var (t, b) = IssueComposer.Compose(impact, f); return new IssueOutcome(f.Id, t, "preview", null, b); }).ToList();

        var login = await Gh(["api", "user", "--jq", ".login"], ct);
        if (!IssueComposer.OwnedBy(repo, login))
            throw new McpException($"{repo.Slug} is not owned by the active gh account ({login}); patch watch files issues only in your own repos.");

        var filed = FiledStore.Load(ws);
        var existing = await ExistingMarkersAsync(repo, label, ct);
        await ProcessRunner.RunAsync("gh", ["label", "create", label, "-R", repo.Slug, "--color", "FBCA04",
            "--description", "Game update follow-up found by sts2-dev-mcp"], null, 60, ct); // fails harmlessly when it exists

        var outcomes = new List<IssueOutcome>();
        foreach (var f in findings)
        {
            var (title, body) = IssueComposer.Compose(impact, f);
            if (filed.TryGetValue(f.Id, out var known) || existing.TryGetValue(f.Id, out known))
            {
                outcomes.Add(new IssueOutcome(f.Id, title, "exists", known, null));
                continue;
            }
            var bodyFile = Path.Combine(Path.GetTempPath(), $"sts2-patch-issue-{f.Id}.md");
            await File.WriteAllTextAsync(bodyFile, body, ct);
            try
            {
                var url = await Gh(["issue", "create", "-R", repo.Slug, "--title", title, "--body-file", bodyFile, "--label", label], ct);
                filed[f.Id] = url;
                FiledStore.Save(ws, filed);
                outcomes.Add(new IssueOutcome(f.Id, title, "created", url, null));
            }
            catch (McpException ex) { outcomes.Add(new IssueOutcome(f.Id, title, "failed: " + ex.Message, null, null)); }
            finally { File.Delete(bodyFile); }
        }
        return outcomes;
    }

    private static async Task<Dictionary<string, string>> ExistingMarkersAsync(GitHubRepo repo, string label, CancellationToken ct)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        var result = await ProcessRunner.RunAsync("gh", ["issue", "list", "-R", repo.Slug, "--state", "all", "--label", label,
            "--limit", "500", "--json", "url,body"], null, 60, ct);
        if (!result.Succeeded) return found;
        using var doc = JsonDocument.Parse(result.StdOut);
        foreach (var issue in doc.RootElement.EnumerateArray())
        {
            var body = issue.GetProperty("body").GetString() ?? "";
            foreach (Match m in Regex.Matches(body, @"sts2-dev-mcp:finding:([0-9a-f]{12})"))
                found[m.Groups[1].Value] = issue.GetProperty("url").GetString() ?? "";
        }
        return found;
    }

    private static async Task<string> Gh(IEnumerable<string> args, CancellationToken ct)
    {
        var result = await ProcessRunner.RunAsync("gh", args, null, 120, ct);
        if (!result.Succeeded) throw new McpException($"gh failed: {(result.StdErr + result.StdOut).Trim()}");
        return result.StdOut.Trim();
    }
}

/// <summary>Finding id to issue url for every issue patch watch filed from this machine (<c>.cache/patch-watch/filed.json</c>).</summary>
internal static class FiledStore
{
    private static string PathOf(Workspace ws) => Path.Combine(PatchWatchPaths.Dir(ws), "filed.json");

    public static Dictionary<string, string> Load(Workspace ws)
    {
        var path = PathOf(ws);
        if (!File.Exists(path)) return new Dictionary<string, string>(StringComparer.Ordinal);
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? []; }
        catch (JsonException) { return new Dictionary<string, string>(StringComparer.Ordinal); }
    }

    public static void Save(Workspace ws, Dictionary<string, string> filed) =>
        PatchWatchPaths.WriteAtomic(PathOf(ws), JsonSerializer.Serialize(filed, PatchWatchPaths.Json));
}
