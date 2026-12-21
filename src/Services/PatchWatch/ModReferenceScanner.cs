using System.Text;
using System.Text.RegularExpressions;

namespace Sts2DevMcp.Services.PatchWatch;

/// <summary>
/// Finds the vanilla (game and BaseLib) types a mod's C# source references, and its harmony patch targets, with plain
/// text analysis: a capitalized identifier counts when a type of that name lives in a namespace the file imports
/// (<c>using</c>, <c>global using</c>, <c>using static</c>, aliases) or when it is written fully qualified. Comments and
/// string literals never count; the mod's own type names shadow vanilla names (a mod's <c>ModConfig</c> is not
/// BaseLib's). Build output, tests and worktrees are skipped.
/// </summary>
public static partial class ModReferenceScanner
{
    private static readonly HashSet<string> SkippedDirs = new(StringComparer.OrdinalIgnoreCase)
        { "obj", "bin", "tests", "test", "worktrees", ".godot", ".git", "node_modules", "dist", "decompiled", ".claude" };

    [GeneratedRegex(@"^\s*(global\s+)?using\s+(static\s+)?(?:(\w+)\s*=\s*)?([\w.]+)\s*;", RegexOptions.Multiline)]
    private static partial Regex UsingRegex();

    [GeneratedRegex(@"\b(?:class|struct|record|interface|enum)\s+(?:struct\s+|class\s+)?([A-Z]\w*)")]
    private static partial Regex DeclarationRegex();

    [GeneratedRegex(@"(?<![\w.@])((?:MegaCrit|BaseLib)(?:\.\w+)+)")]
    private static partial Regex QualifiedRegex();

    [GeneratedRegex(@"(?<![\w.@])([A-Z]\w*)")]
    private static partial Regex IdentifierRegex();

    [GeneratedRegex(@"\[\s*HarmonyPatch\s*(?:\((?<args>[^\]]*)\))?\s*\]")]
    private static partial Regex HarmonyAttributeRegex();

    [GeneratedRegex(@"AccessTools\.\w+\(\s*typeof\(\s*(?<type>[\w.]+)\s*\)\s*,\s*(?:nameof\(\s*(?<nameof>[\w.]+)\s*\)|""(?<str>\w+)"")")]
    private static partial Regex AccessToolsRegex();

    [GeneratedRegex(@"typeof\(\s*([\w.]+)\s*\)")]
    private static partial Regex TypeofRegex();

    [GeneratedRegex(@"nameof\(\s*([\w.]+)\s*\)|""(\w+)""")]
    private static partial Regex MethodArgRegex();

    /// <summary>Scans every .cs file under <paramref name="modRoot"/>; only files with at least one reference are returned.</summary>
    public static List<FileReferences> Scan(string modRoot, VanillaTypeIndex index)
    {
        var files = EnumerateSources(modRoot).ToList();
        var sources = files.ToDictionary(f => f, File.ReadAllText);

        // first pass: names the mod declares itself, and global usings that apply to every file
        var ownTypes = new HashSet<string>(StringComparer.Ordinal);
        var globalUsings = new List<string>();
        foreach (var src in sources.Values)
        {
            var code = SourceText.Strip(src, blankStrings: true);
            foreach (Match m in DeclarationRegex().Matches(code)) ownTypes.Add(m.Groups[1].Value);
            foreach (Match m in UsingRegex().Matches(code))
                if (m.Groups[1].Success && !m.Groups[2].Success && !m.Groups[3].Success) globalUsings.Add(m.Groups[4].Value);
        }

        var result = new List<FileReferences>();
        foreach (var (file, src) in sources)
        {
            var rel = Path.GetRelativePath(modRoot, file).Replace('\\', '/');
            var refs = ScanSource(rel, src, index, ownTypes, globalUsings);
            if (refs.Types.Count > 0 || refs.HarmonyTargets.Count > 0) result.Add(refs);
        }
        return result.OrderBy(r => r.RelativePath, StringComparer.Ordinal).ToList();
    }

    /// <summary>Scans one source file. <paramref name="ownTypes"/> are names the mod declares (never resolved as vanilla).</summary>
    public static FileReferences ScanSource(string relativePath, string source, VanillaTypeIndex index,
        IReadOnlySet<string> ownTypes, IReadOnlyCollection<string>? globalUsings = null)
    {
        var withStrings = SourceText.Strip(source, blankStrings: false);
        var code = SourceText.Strip(source, blankStrings: true);

        var imported = new HashSet<string>(globalUsings ?? [], StringComparer.Ordinal);
        var aliases = new Dictionary<string, VanillaType>(StringComparer.Ordinal);
        var found = new Dictionary<string, VanillaType>(StringComparer.Ordinal);
        foreach (Match m in UsingRegex().Matches(code))
        {
            var target = m.Groups[4].Value;
            if (m.Groups[2].Success || m.Groups[3].Success)
            {
                // using static X.Y.T; or using A = X.Y.T; both name a type
                if (ResolveQualifiedName(target, index) is { } t)
                {
                    found[t.Path] = t;
                    if (m.Groups[3].Success) aliases[m.Groups[3].Value] = t;
                }
            }
            else imported.Add(target);
        }

        VanillaType? ResolveName(string name)
        {
            if (aliases.TryGetValue(name, out var aliased)) return aliased;
            if (name.Contains('.')) return ResolveQualifiedName(name, index) ?? ResolveName(name[..name.IndexOf('.')]);
            return ownTypes.Contains(name) ? null : index.Resolve(name, imported);
        }

        foreach (Match m in QualifiedRegex().Matches(code))
            if (ResolveQualifiedName(m.Groups[1].Value, index) is { } t) found[t.Path] = t;
        foreach (Match m in IdentifierRegex().Matches(code))
            if (ResolveName(m.Groups[1].Value) is { } t) found[t.Path] = t;

        var targets = new List<PatchedMember>();
        VanillaType? classLevel = null;
        foreach (Match m in HarmonyAttributeRegex().Matches(withStrings))
        {
            var args = m.Groups["args"].Value;
            var typeMatch = TypeofRegex().Match(args);
            var type = typeMatch.Success ? ResolveName(typeMatch.Groups[1].Value) : classLevel;
            var method = MethodName(MethodArgRegex().Match(typeMatch.Success ? args[(typeMatch.Index + typeMatch.Length)..] : args));
            if (type is null) continue;
            if (typeMatch.Success && method is null) classLevel = type;
            AddTarget(targets, type, method);
        }
        foreach (Match m in AccessToolsRegex().Matches(withStrings))
        {
            if (ResolveName(m.Groups["type"].Value) is not { } type) continue;
            var method = m.Groups["nameof"].Success ? LastSegment(m.Groups["nameof"].Value) : m.Groups["str"].Value;
            AddTarget(targets, type, method);
        }
        foreach (var t in targets) found[t.Type.Path] = t.Type;

        return new FileReferences(relativePath, found.Values.OrderBy(t => t.Path, StringComparer.Ordinal).ToList(), targets);
    }

    private static void AddTarget(List<PatchedMember> targets, VanillaType type, string? method)
    {
        // a class-level attribute without a method is superseded by a method-level one for the same type
        if (method is not null) targets.RemoveAll(t => t.Type.Path == type.Path && t.Method is null);
        else if (targets.Any(t => t.Type.Path == type.Path)) return;
        if (!targets.Any(t => t.Type.Path == type.Path && t.Method == method)) targets.Add(new PatchedMember(type, method));
    }

    private static string? MethodName(Match m) =>
        !m.Success ? null : m.Groups[1].Success ? LastSegment(m.Groups[1].Value) : m.Groups[2].Value;

    private static string LastSegment(string dotted) => dotted[(dotted.LastIndexOf('.') + 1)..];

    /// <summary>Resolves <c>A.B.C.Type</c> (also <c>A.B.C.Type.Member</c>) against the index by trying each split point.</summary>
    private static VanillaType? ResolveQualifiedName(string dotted, VanillaTypeIndex index)
    {
        var parts = dotted.Split('.');
        for (var i = parts.Length - 1; i >= 1; i--)
        {
            var ns = string.Join('.', parts[..i]);
            if (index.ResolveQualified(ns, parts[i]) is { } t) return t;
        }
        return null;
    }

    private static IEnumerable<string> EnumerateSources(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var sub in Directory.EnumerateDirectories(dir))
                if (!SkippedDirs.Contains(Path.GetFileName(sub))) pending.Push(sub);
            foreach (var f in Directory.EnumerateFiles(dir, "*.cs")) yield return f;
        }
    }
}

/// <summary>Blanks C# comments (and optionally string and char literals) with spaces, keeping offsets and line breaks.</summary>
public static class SourceText
{
    /// <summary>Returns <paramref name="source"/> with comments, and string/char literals when asked, replaced by spaces.</summary>
    public static string Strip(string source, bool blankStrings)
    {
        var sb = new StringBuilder(source.Length);
        var i = 0;
        void Blank(int end, bool keep)
        {
            for (; i < end && i < source.Length; i++)
                sb.Append(keep || source[i] is '\n' or '\r' ? source[i] : ' ');
        }
        while (i < source.Length)
        {
            var c = source[i];
            var next = i + 1 < source.Length ? source[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                var end = source.IndexOf('\n', i);
                Blank(end < 0 ? source.Length : end, false);
            }
            else if (c == '/' && next == '*')
            {
                var end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                Blank(end < 0 ? source.Length : end + 2, false);
            }
            else if (c == '"' && next == '"' && i + 2 < source.Length && source[i + 2] == '"')
            {
                var end = source.IndexOf("\"\"\"", i + 3, StringComparison.Ordinal);
                Blank(end < 0 ? source.Length : end + 3, !blankStrings);
            }
            else if (c == '"' || c == '\'')
            {
                // verbatim strings (@"..." or $@"...") escape quotes by doubling them, others by backslash
                var verbatim = i > 0 && source[i - 1] == '@' || i > 1 && source[i - 1] == '$' && source[i - 2] == '@';
                var j = i + 1;
                while (j < source.Length)
                {
                    if (!verbatim && source[j] == '\\') { j += 2; continue; }
                    if (source[j] == c)
                    {
                        if (verbatim && j + 1 < source.Length && source[j + 1] == c) { j += 2; continue; }
                        break;
                    }
                    if (source[j] == '\n' && !verbatim) break;
                    j++;
                }
                Blank(Math.Min(j + 1, source.Length), !blankStrings);
            }
            else sb.Append(source[i++]);
        }
        return sb.ToString();
    }
}
