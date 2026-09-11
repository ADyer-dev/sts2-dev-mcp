using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using Sts2DevMcp.Services;

namespace Sts2DevMcp.Compendium;

/// <summary>A loaded compendium plus where it came from.</summary>
public sealed record CompendiumHandle(CompendiumData Data, ReferenceStatus Status, string CachePath, bool Rebuilt);

/// <summary>
/// Owns the per-version compendium cache: <c>decompiled/&lt;branch&gt;/&lt;version&gt;.compendium.json</c>, built lazily the
/// first time a tool needs it and rebuilt when the extractor version changes or a caller forces it. Localization text
/// comes from the game's pck via the same extraction path <c>ref_search_localization</c> uses, so the compendium never
/// touches the game folder except to read the pck.
/// </summary>
public sealed class CompendiumStore(Workspace ws, ILogger<CompendiumStore> logger)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private CompendiumHandle? _current;
    private List<(ContentRecord Record, string Haystack)>? _index;

    /// <summary>Loads or builds the compendium for the installed game's branch (or an explicit one).</summary>
    public async Task<CompendiumHandle> GetAsync(bool force = false, string? branch = null, CancellationToken ct = default)
    {
        ws.AssertDecompiledHasNoRemote();
        var paths = GamePaths.Detect();
        var status = ReferenceStatusProvider.Compute(ws, paths, branch);
        if (status.Status == "missing")
            throw new McpException($"No decompiled reference for branch '{status.Branch}'. Run ref_refresh_decompiled first. {status.Detail}");

        var cachePath = Path.Combine(ws.DecompiledDir, status.Branch, $"{status.DecompiledVersion}.compendium.json");
        await _gate.WaitAsync(ct);
        try
        {
            if (!force && _current is not null && _current.CachePath == cachePath)
                return _current with { Status = status, Rebuilt = false };

            if (!force && File.Exists(cachePath))
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize<CompendiumData>(await File.ReadAllTextAsync(cachePath, ct), Json);
                    if (loaded is not null && loaded.ExtractorVersion == CompendiumExtractor.Version)
                    {
                        _index = null;
                        return _current = new CompendiumHandle(loaded, status, cachePath, false);
                    }
                    logger.LogInformation("compendium cache at {Path} is from extractor {Version}; rebuilding", cachePath, loaded?.ExtractorVersion);
                }
                catch (JsonException ex)
                {
                    logger.LogWarning(ex, "compendium cache at {Path} is unreadable; rebuilding", cachePath);
                }
            }

            var data = await BuildAsync(status, ct);
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(data, Json), ct);
            _index = null;
            return _current = new CompendiumHandle(data, status, cachePath, true);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<CompendiumData> BuildAsync(ReferenceStatus status, CancellationToken ct)
    {
        var sts2Root = Path.Combine(ws.DecompiledDir, status.Branch, "sts2");
        if (!Directory.Exists(sts2Root)) throw new McpException($"{sts2Root} does not exist; the reference for branch '{status.Branch}' is incomplete.");

        var loc = await LoadLocalizationAsync(ct);
        var started = DateTimeOffset.UtcNow;
        var data = new CompendiumExtractor(sts2Root, ws.DecompiledDir).Extract(loc);
        data.Branch = status.Branch;
        data.Tag = status.Tag;
        data.GameVersion = status.DecompiledVersion;
        data.GameCommit = status.DecompiledCommit;
        data.BuiltAt = started.ToString("yyyy-MM-ddTHH:mm:ssZ");
        data.SourceRoot = Path.GetRelativePath(ws.DecompiledDir, sts2Root).Replace('\\', '/');
        logger.LogInformation("compendium built in {Ms} ms: {Counts}", (DateTimeOffset.UtcNow - started).TotalMilliseconds, string.Join(", ", data.Counts.Select(kv => $"{kv.Key}={kv.Value}")));
        return data;
    }

    /// <summary>Extracts the English tables from the game's pck into the server cache when they are not there yet.</summary>
    private async Task<LocalizationTables> LoadLocalizationAsync(CancellationToken ct)
    {
        var outDir = Path.Combine(ws.CacheDir, "pck", "SlayTheSpire2");
        var engDir = Path.Combine(outDir, "localization", "eng");
        var paths = GamePaths.Detect();
        var pck = Path.Combine(paths.Sts2Path, "SlayTheSpire2.pck");
        if (!File.Exists(pck))
        {
            logger.LogWarning("game pck not found at {Pck}; compendium text will be missing unless a previous extraction exists", pck);
            return LocalizationTables.Load(engDir);
        }
        // re-extract when the pck is newer than what we have, so a game update refreshes the text
        // ref_search_localization extracts single tables into the same folder, so presence of one file is not enough
        var cardsTable = Path.Combine(engDir, "cards.json");
        var stale = !File.Exists(cardsTable) || File.GetLastWriteTimeUtc(cardsTable) < File.GetLastWriteTimeUtc(pck);
        if (stale)
        {
            Directory.CreateDirectory(outDir);
            var script = Path.Combine(ws.ScriptsDir, "pck-extract.py");
            var result = await ProcessRunner.RunAsync("python", [script, pck, "--extract", outDir, "--filter", @"^localization/eng/[a-z_]+\.json$"], ws.ScriptsDir, 300, ct);
            if (!result.Succeeded) logger.LogWarning("pck-extract.py failed: {Err}", result.StdErr.Trim());
        }
        return LocalizationTables.Load(engDir);
    }

    /// <summary>Lower-cased searchable text per record, built once per loaded compendium.</summary>
    public List<(ContentRecord Record, string Haystack)> Index(CompendiumData data)
    {
        if (_index is not null) return _index;
        var list = new List<(ContentRecord, string)>();
        foreach (var r in data.All)
        {
            var sb = new StringBuilder();
            sb.Append(r.Id).Append(' ').Append(r.ClassName).Append(' ').Append(r.Title).Append(' ').Append(r.Description).Append(' ');
            if (r.Text is not null) foreach (var v in r.Text.Values) sb.Append(v).Append(' ');
            if (r.Rendered is not null) sb.Append(r.Rendered).Append(' ');
            if (r.Vars is not null) foreach (var v in r.Vars) sb.Append(v.Name).Append(' ');
            switch (r)
            {
                case CardRecord c: sb.Append(string.Join(' ', c.Keywords)).Append(' ').Append(string.Join(' ', c.Tags)).Append(' ').Append(string.Join(' ', c.Characters)); break;
                case MonsterRecord m:
                    foreach (var mv in m.Moves) sb.Append(mv.StateId).Append(' ').Append(mv.Title).Append(' ');
                    if (m.Ai?.Summary is not null) sb.Append(m.Ai.Summary).Append(' ');
                    break;
                case EventRecord e: foreach (var o in e.Options) sb.Append(o.Title).Append(' ').Append(o.Description).Append(' '); break;
            }
            list.Add((r, sb.ToString().ToLowerInvariant()));
        }
        return _index = list;
    }
}
