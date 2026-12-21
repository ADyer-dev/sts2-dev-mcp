namespace Sts2DevMcp.Services.PatchWatch;

/// <summary>
/// Maps decompiled paths to types. The decompile script writes one file per top-level type at
/// <c>&lt;branch&gt;/&lt;assembly&gt;/&lt;namespace&gt;/&lt;Type&gt;.cs</c>; generic types are named <c>Type`N.cs</c>. Paths here
/// are relative to the branch folder, so the same type has the same path on every branch.
/// </summary>
public static class ContentChanges
{
    /// <summary>
    /// Parses <c>git diff --name-status</c> output into type changes. A rename becomes a removal
    /// plus an addition so both names stay searchable. Anything that is not a type file is skipped.
    /// </summary>
    public static List<TypeChange> ParseNameStatus(string output)
    {
        var changes = new List<TypeChange>();
        foreach (var raw in output.Replace("\r", "").Split('\n'))
        {
            var parts = raw.Split('\t');
            if (parts.Length < 2 || parts[0].Length == 0) continue;
            var status = parts[0][0];
            if (status == 'R' && parts.Length >= 3)
            {
                Add(changes, parts[1], ChangeKind.Removed);
                Add(changes, parts[2], ChangeKind.Added);
                continue;
            }
            var kind = status switch { 'A' => ChangeKind.Added, 'D' => ChangeKind.Removed, 'M' => ChangeKind.Modified, _ => (ChangeKind?)null };
            if (kind is { } k) Add(changes, parts[1], k);
        }
        return changes;
    }

    /// <summary>The type a decompiled path holds, or null when the path is not a type file.</summary>
    public static VanillaType? TypeFromPath(string path)
    {
        var segments = path.Trim().Split('/');
        if (segments.Length != 3 || !segments[2].EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return null;
        var name = segments[2][..^3];
        var tick = name.IndexOf('`');
        if (tick > 0) name = name[..tick];
        return new VanillaType(segments[0], segments[1], name, path.Trim());
    }

    private static void Add(List<TypeChange> changes, string path, ChangeKind kind)
    {
        if (TypeFromPath(path) is { } t) changes.Add(new TypeChange(t.Assembly, t.Namespace, t.TypeName, kind, t.Path));
    }
}

/// <summary>Every decompiled type of one branch at one tag, looked up by simple name.</summary>
public sealed class VanillaTypeIndex
{
    private readonly Dictionary<string, List<VanillaType>> _byName = new(StringComparer.Ordinal);

    /// <summary>Builds the index from folder-relative paths (<c>git ls-tree -r --name-only &lt;tag&gt;:&lt;folder&gt;</c>).</summary>
    public static VanillaTypeIndex FromPaths(IEnumerable<string> paths)
    {
        var index = new VanillaTypeIndex();
        foreach (var p in paths) index.Add(ContentChanges.TypeFromPath(p));
        return index;
    }

    /// <summary>Adds a type (null is ignored); used to keep types removed in the newer tag resolvable.</summary>
    public void Add(VanillaType? type)
    {
        if (type is null) return;
        if (!_byName.TryGetValue(type.TypeName, out var list)) _byName[type.TypeName] = list = [];
        if (!list.Any(t => t.Path == type.Path)) list.Add(type);
    }

    /// <summary>All types with this simple name, in any namespace.</summary>
    public IReadOnlyList<VanillaType> Lookup(string typeName) =>
        _byName.TryGetValue(typeName, out var list) ? list : [];

    /// <summary>The type with this simple name in one of the imported namespaces, or null.</summary>
    public VanillaType? Resolve(string typeName, IReadOnlyCollection<string> importedNamespaces) =>
        _byName.TryGetValue(typeName, out var list) ? list.FirstOrDefault(t => importedNamespaces.Contains(t.Namespace)) : null;

    /// <summary>The type with this exact namespace and simple name, or null.</summary>
    public VanillaType? ResolveQualified(string ns, string typeName) =>
        _byName.TryGetValue(typeName, out var list) ? list.FirstOrDefault(t => t.Namespace == ns) : null;
}
