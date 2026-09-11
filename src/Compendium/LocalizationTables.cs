using System.Text.Json;

namespace Sts2DevMcp.Compendium;

/// <summary>
/// The game's English localization tables (<c>localization/eng/*.json</c> extracted from the pck), keyed by table
/// name then by flat key such as <c>BACKFLIP.description</c>. Non-string values are ignored; the tables the
/// compendium reads are flat string maps.
/// </summary>
public sealed class LocalizationTables
{
    private readonly Dictionary<string, Dictionary<string, string>> _tables = new(StringComparer.OrdinalIgnoreCase);

    public bool IsEmpty => _tables.Count == 0;
    public IEnumerable<string> TableNames => _tables.Keys;

    /// <summary>Loads every <c>*.json</c> directly inside <paramref name="engDir"/>; a missing folder yields an empty set.</summary>
    public static LocalizationTables Load(string engDir)
    {
        var tables = new LocalizationTables();
        if (!Directory.Exists(engDir)) return tables;
        foreach (var file in Directory.EnumerateFiles(engDir, "*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var prop in doc.RootElement.EnumerateObject())
                    if (prop.Value.ValueKind == JsonValueKind.String) map[prop.Name] = prop.Value.GetString() ?? "";
            }
            catch (JsonException)
            {
                continue;
            }
            tables[name] = map;
        }
        return tables;
    }

    public Dictionary<string, string>? this[string table]
    {
        get => _tables.GetValueOrDefault(table);
        private set { if (value is not null) _tables[table] = value; }
    }

    public string? Get(string table, string key) => _tables.TryGetValue(table, out var t) && t.TryGetValue(key, out var v) ? v : null;

    /// <summary>All entries whose key starts with <c>prefix</c>, with the prefix removed from the returned keys.</summary>
    public IEnumerable<KeyValuePair<string, string>> WithPrefix(string table, string prefix)
    {
        if (!_tables.TryGetValue(table, out var t)) yield break;
        foreach (var (k, v) in t)
            if (k.StartsWith(prefix, StringComparison.Ordinal)) yield return new(k[prefix.Length..], v);
    }
}
