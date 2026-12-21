namespace Sts2DevMcp.Services.PatchWatch;

/// <summary>Version arithmetic on decompiled-repo tags (<c>&lt;branch&gt;-v&lt;major.minor.patch&gt;</c>).</summary>
public static class VersionTags
{
    /// <summary>Parses "0.113.0", "v0.113.0" or "main-v0.113.0"; null when there is no version.</summary>
    public static Version? Parse(string tagOrVersion)
    {
        var s = tagOrVersion.Trim();
        var dash = s.LastIndexOf("-v", StringComparison.OrdinalIgnoreCase);
        if (dash >= 0) s = s[(dash + 2)..];
        s = s.TrimStart('v', 'V');
        return Version.TryParse(s, out var v) ? v : null;
    }

    /// <summary>"public-beta" for "public-beta-v0.113.0"; empty when the text is not a version tag.</summary>
    public static string BranchOf(string tag)
    {
        var dash = tag.LastIndexOf("-v", StringComparison.OrdinalIgnoreCase);
        return dash > 0 ? tag[..dash] : "";
    }

    /// <summary>The branch holding the newest version; live wins when a beta has the same version. Null without tags.</summary>
    public static string? NewestBranch(IEnumerable<string> tags) =>
        tags.Select(t => (Branch: BranchOf(t), Version: Parse(t)))
            .Where(x => x.Version is not null && x.Branch.Length > 0)
            .OrderByDescending(x => x.Version).ThenByDescending(x => x.Branch == ReferenceStatusProvider.MainBranch)
            .Select(x => x.Branch).FirstOrDefault();

    /// <summary>"v0.113.0" for a tag, the input itself when it has no version.</summary>
    public static string VersionOf(string tag) => Parse(tag) is { } v ? $"v{v}" : tag;

    /// <summary>Tags of <paramref name="branch"/> with a parsable version, oldest first.</summary>
    public static List<(string Tag, Version Version)> OfBranch(IEnumerable<string> tags, string branch) =>
        tags.Where(t => BranchOf(t).Equals(branch, StringComparison.OrdinalIgnoreCase))
            .Select(t => (Tag: t, Version: Parse(t)))
            .Where(x => x.Version is not null)
            .Select(x => (x.Tag, x.Version!))
            .OrderBy(x => x.Item2)
            .ToList();

    /// <summary>Newest tag of the branch by version, or null.</summary>
    public static string? NewestTag(IEnumerable<string> tags, string branch) =>
        OfBranch(tags, branch).Select(x => x.Tag).LastOrDefault();

    /// <summary>
    /// The tag a mod with this <c>min_game_version</c> was last ported to: the exact tag, else the newest older tag
    /// (a version that was never decompiled locally), else null. Every branch counts, since live and beta share one
    /// version sequence; <paramref name="branch"/> only decides between tags of the same version.
    /// </summary>
    public static string? BaselineTag(IEnumerable<string> tags, string branch, string minGameVersion)
    {
        if (Parse(minGameVersion) is not { } min) return null;
        return tags.Select(t => (Tag: t, Version: Parse(t)))
            .Where(x => x.Version is not null && x.Version <= min)
            .OrderByDescending(x => x.Version).ThenByDescending(x => BranchOf(x.Tag).Equals(branch, StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Tag).FirstOrDefault();
    }
}
