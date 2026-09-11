using System.Runtime.CompilerServices;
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
/// Owns the per-branch, per-version compendium cache: <c>decompiled/&lt;branch&gt;/&lt;version&gt;.compendium.json</c>, built
/// lazily the first time a tool needs it and rebuilt when the extractor version changes or a caller forces it. One
/// loaded compendium is kept in memory per cache file, so a session can ask about the live and a beta branch in turn
/// without rebuilding either. Localization text comes from the pck of that branch's install via the same extraction
/// path <c>ref_search_localization</c> uses (one extraction folder per branch, see <see cref="Workspace.PckCacheDir"/>),
/// so the compendium never touches a game folder except to read the pck.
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
    private readonly Dictionary<string, CompendiumHandle> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConditionalWeakTable<CompendiumData, List<(ContentRecord Record, string Haystack)>> _indexes = new();

    /// <summary>Loads or builds the compendium for the default branch (or an explicit one).</summary>
    public async Task<CompendiumHandle> GetAsync(bool force = false, string? branch = null, CancellationToken ct = default)
    {
        ws.AssertDecompiledHasNoRemote();
        var installs = GamePaths.DetectBranches(ws);
        var status = ReferenceStatusProvider.Compute(ws, installs, branch);
        if (status.Status == "missing")
            throw new McpException($"No decompiled reference for branch '{status.Branch}'. Run ref_refresh_decompiled branch='{status.Branch}' first. {status.Detail}");

        var cachePath = Path.Combine(ws.DecompiledDir, status.Branch, $"{status.DecompiledVersion}.compendium.json");
        await _gate.WaitAsync(ct);
        try
        {
            if (!force && _loaded.TryGetValue(cachePath, out var current))
                return current with { Status = status, Rebuilt = false };

            if (!force && File.Exists(cachePath))
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize<CompendiumData>(await File.ReadAllTextAsync(cachePath, ct), Json);
                    if (loaded is not null && loaded.ExtractorVersion == CompendiumExtractor.Version)
                        return _loaded[cachePath] = new CompendiumHandle(loaded, status, cachePath, false);
                    logger.LogInformation("compendium cache at {Path} is from extractor {Version}; rebuilding", cachePath, loaded?.ExtractorVersion);
                }
                catch (JsonException ex)
                {
                    logger.LogWarning(ex, "compendium cache at {Path} is unreadable; rebuilding", cachePath);
                }
            }

            var install = installs.FirstOrDefault(i => i.Branch.Equals(status.Branch, StringComparison.OrdinalIgnoreCase));
            var data = await BuildAsync(status, install, ct);
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(data, Json), ct);
            return _loaded[cachePath] = new CompendiumHandle(data, status, cachePath, true);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<CompendiumData> BuildAsync(ReferenceStatus status, BranchInstall? install, CancellationToken ct)
    {
        var sts2Root = Path.Combine(ws.DecompiledDir, status.Branch, "sts2");
        if (!Directory.Exists(sts2Root)) throw new McpException($"{sts2Root} does not exist; the reference for branch '{status.Branch}' is incomplete.");

        var loc = await LoadLocalizationAsync(status.Branch, install, ct);
        var started = DateTimeOffset.UtcNow;
        var data = new CompendiumExtractor(sts2Root, ws.DecompiledDir).Extract(loc);
        data.Branch = status.Branch;
        data.Tag = status.Tag;
        data.GameVersion = status.DecompiledVersion;
        data.GameCommit = status.DecompiledCommit;
        data.BuiltAt = started.ToString("yyyy-MM-ddTHH:mm:ssZ");
        data.SourceRoot = Path.GetRelativePath(ws.DecompiledDir, sts2Root).Replace('\\', '/');
        logger.LogInformation("compendium for {Branch} built in {Ms} ms: {Counts}", status.Branch, (DateTimeOffset.UtcNow - started).TotalMilliseconds, string.Join(", ", data.Counts.Select(kv => $"{kv.Key}={kv.Value}")));
        return data;
    }

    /// <summary>
    /// Extracts the English tables from the branch install's pck into that branch's cache folder when they are not
    /// there yet or the pck is newer. A branch with no install on this machine reads whatever its cache folder holds;
    /// when that is empty too, the live branch's tables are used with a warning, so text may lag the beta.
    /// </summary>
    private async Task<LocalizationTables> LoadLocalizationAsync(string branch, BranchInstall? install, CancellationToken ct)
    {
        var pck = install is null ? null : Path.Combine(install.Sts2Path, "SlayTheSpire2.pck");
        var outDir = ws.PckCacheDir("SlayTheSpire2.pck", branch);
        var engDir = Path.Combine(outDir, "localization", "eng");
        if (pck is null || !File.Exists(pck))
        {
            if (Directory.Exists(engDir)) return LocalizationTables.Load(engDir);
            var mainEng = Path.Combine(ws.PckCacheDir("SlayTheSpire2.pck", ReferenceStatusProvider.MainBranch), "localization", "eng");
            logger.LogWarning("no pck for branch {Branch} (install: {Pck}); using the main branch's extracted tables from {Dir} if present", branch, pck ?? "none", mainEng);
            return LocalizationTables.Load(mainEng);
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

    /// <summary>Lower-cased searchable text per record, built once per loaded compendium and dropped with it.</summary>
    public List<(ContentRecord Record, string Haystack)> Index(CompendiumData data)
    {
        if (_indexes.TryGetValue(data, out var existing)) return existing;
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
        _indexes.AddOrUpdate(data, list);
        return list;
    }
}
