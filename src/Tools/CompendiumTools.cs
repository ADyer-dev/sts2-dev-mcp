using System.ComponentModel;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Sts2DevMcp.Compendium;
using Sts2DevMcp.Services;

namespace Sts2DevMcp.Tools;

/// <summary>Where a compendium answer came from; attached to every result so an agent knows the game version it describes.</summary>
public sealed record CompendiumSource(string GameVersion, string Branch, string CachePath, bool RebuiltThisCall, ReferenceStatus ReferenceStatus, string Reminder);

public sealed record RecordSummary(string Kind, string Id, string ClassName, string? Title, string Stats, string SourceType);

public sealed record OverviewResult(string Markdown, Dictionary<string, int> Counts, int Warnings, CompendiumSource Source);

/// <summary>Record is typed as object so the serializer emits the runtime type; a ContentRecord-typed field would drop every kind-specific property.</summary>
public sealed record GetResult(object Record, CompendiumSource Source);

public sealed record SearchResult(int TotalMatches, RecordSummary[] Results, bool Truncated, CompendiumSource Source);

public sealed record ListResult(string Kind, int Total, int Page, int PageSize, RecordSummary[] Results, CompendiumSource Source);

public sealed record ActResult(ActRecord Act, Dictionary<string, EncounterRecord[]> Encounters, RecordSummary[] Monsters, RecordSummary[] Events, RecordSummary[] Ancients, CompendiumSource Source);

public sealed record CharacterResult(CharacterRecord Character, CardRecord[] StartingDeck, RelicRecord[] StartingRelics, PoolRecord[] Pools, Dictionary<string, int> CardPoolByRarity, CompendiumSource Source);

public sealed record RulesResult(RuleTopic Topic, string[] AvailableTopics, CompendiumSource Source);

public sealed record StatsResult(string Kind, string GroupBy, int Total, Dictionary<string, int> Counts, CompendiumSource Source);

public sealed record RefreshResultC(Dictionary<string, int> Counts, string[] Warnings, CompendiumSource Source);

/// <summary>
/// Structured, searchable knowledge of every vanilla card, relic, potion, power, monster, encounter, event, character
/// and act, plus the placement rules (pools, act encounter buckets, map generation, reward odds, prices), extracted
/// from the decompiled reference and joined to the game's localization. Facts only; algorithms are cited by type so
/// the agent reads them with ref_get_type instead of trusting a summary.
/// </summary>
[McpServerToolType]
public static class CompendiumTools
{
    private static readonly Dictionary<string, string> KindAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["card"] = "card", ["cards"] = "card", ["relic"] = "relic", ["relics"] = "relic", ["potion"] = "potion", ["potions"] = "potion",
        ["power"] = "power", ["powers"] = "power", ["monster"] = "monster", ["monsters"] = "monster", ["enemy"] = "monster", ["enemies"] = "monster",
        ["encounter"] = "encounter", ["encounters"] = "encounter", ["fight"] = "encounter", ["fights"] = "encounter",
        ["event"] = "event", ["events"] = "event", ["ancient"] = "ancient", ["ancients"] = "ancient",
        ["character"] = "character", ["characters"] = "character", ["act"] = "act", ["acts"] = "act", ["pool"] = "pool", ["pools"] = "pool",
        ["orb"] = "orb", ["orbs"] = "orb", ["enchantment"] = "enchantment", ["enchantments"] = "enchantment",
        ["affliction"] = "affliction", ["afflictions"] = "affliction", ["modifier"] = "modifier", ["modifiers"] = "modifier",
    };

    private static readonly string[] Facets = ["rarity", "type", "cost", "character", "pool", "act", "keyword", "tag", "bucket", "target", "usage", "deprecated"];

    private const string BranchDesc = "Decompiled branch to answer from: 'main' (the live Steam branch, default) or a beta branch name as listed by env_game_version";

    [McpServerTool(Name = "compendium_overview"), Description(
        "Prime a session with the vanilla game: characters, acts with their bosses and encounter buckets, record counts per kind, " +
        "and the headline placement rules (weak-pool fights, rooms per act, elite cap, card rarity odds, shop prices). Call this " +
        "once before discussing mod design. Builds the compendium cache on first use (about ten seconds). The primer names the " +
        "branch and version it describes; pass branch to prime from a beta instead of the live game.")]
    public static async Task<OverviewResult> Overview(CompendiumStore store, [Description(BranchDesc)] string? branch = null,
        CancellationToken ct = default)
    {
        var h = await store.GetAsync(branch: branch, ct: ct);
        return new OverviewResult(BuildOverview(h.Data), h.Data.Counts, h.Data.Warnings.Count, Source(h));
    }

    [McpServerTool(Name = "compendium_get"), Description(
        "Return one vanilla record with every extracted fact: stats, vars, upgrades, keywords, pools, characters, localized text, " +
        "rendered text (template vars substituted, for cards also after one upgrade), for monsters the move-selection state machine (ai), " +
        "and the source type to read with ref_get_type. kind is card, relic, potion, power, monster, encounter, event, ancient, " +
        "character, act, pool, orb, enchantment, affliction or modifier. name is the class name (Backflip), the model id " +
        "(BACKFLIP) or the localized title (case-insensitive).")]
    public static async Task<GetResult> Get(
        CompendiumStore store,
        [Description("Record kind")] string kind,
        [Description("Class name, model id, or title")] string name,
        [Description(BranchDesc)] string? branch = null,
        CancellationToken ct = default)
    {
        var h = await store.GetAsync(branch: branch, ct: ct);
        var k = Kind(kind);
        var rec = Find(h.Data, k, name) ?? throw new McpException($"No {k} named '{name}'. Try compendium_search.");
        return new GetResult(rec, Source(h));
    }

    [McpServerTool(Name = "compendium_search"), Description(
        "Full-text search across ids, titles, descriptions, vars, keywords and monster moves, with optional filters. Every " +
        "filter is an exact, case-insensitive match on that facet: rarity (Common, Uncommon, Rare...), type (Attack/Skill/Power " +
        "for cards, Buff/Debuff for powers, Monster/Elite/Boss for encounters), cost (number or X), character (Ironclad...), " +
        "pool (IroncladCardPool, ColorlessCardPool...), act (Overgrowth, Underdocks, Hive, Glory), keyword (Exhaust...), " +
        "tag (Strike, Slimes...), bucket (weak/normal/elite/boss/event), target, usage, deprecated (true/false).")]
    public static async Task<SearchResult> Search(
        CompendiumStore store,
        [Description("Words to match; empty matches everything (use filters)")] string query = "",
        [Description("Restrict to one kind")] string? kind = null,
        string? rarity = null, string? type = null, string? cost = null, string? character = null, string? pool = null,
        string? act = null, string? keyword = null, string? tag = null, string? bucket = null, string? target = null,
        string? usage = null, string? deprecated = null,
        [Description("Maximum results")] int limit = 25,
        [Description(BranchDesc)] string? branch = null,
        CancellationToken ct = default)
    {
        var h = await store.GetAsync(branch: branch, ct: ct);
        var filters = Filters(rarity, type, cost, character, pool, act, keyword, tag, bucket, target, usage, deprecated);
        var k = kind is null ? null : Kind(kind);
        var terms = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var hits = store.Index(h.Data)
            .Where(x => k is null || x.Record.Kind == k)
            .Where(x => terms.All(t => x.Haystack.Contains(t)))
            .Where(x => Matches(x.Record, filters))
            .Select(x => x.Record)
            .OrderBy(r => Rank(r, terms))
            .ThenBy(r => r.Id, StringComparer.Ordinal)
            .ToList();
        return new SearchResult(hits.Count, hits.Take(Math.Max(1, limit)).Select(Summary).ToArray(), hits.Count > limit, Source(h));
    }

    [McpServerTool(Name = "compendium_list"), Description(
        "Page through every record of one kind as id, title and a one-line stat summary, with the same filters as compendium_search.")]
    public static async Task<ListResult> List(
        CompendiumStore store,
        [Description("Record kind")] string kind,
        string? rarity = null, string? type = null, string? cost = null, string? character = null, string? pool = null,
        string? act = null, string? keyword = null, string? tag = null, string? bucket = null, string? target = null,
        string? usage = null, string? deprecated = null,
        int page = 1, int pageSize = 100,
        [Description(BranchDesc)] string? branch = null,
        CancellationToken ct = default)
    {
        var h = await store.GetAsync(branch: branch, ct: ct);
        var k = Kind(kind);
        var filters = Filters(rarity, type, cost, character, pool, act, keyword, tag, bucket, target, usage, deprecated);
        var all = h.Data.All.Where(r => r.Kind == k && Matches(r, filters)).OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
        page = Math.Max(1, page); pageSize = Math.Clamp(pageSize, 1, 500);
        return new ListResult(k, all.Count, page, pageSize, all.Skip((page - 1) * pageSize).Take(pageSize).Select(Summary).ToArray(), Source(h));
    }

    [McpServerTool(Name = "compendium_act"), Description(
        "Everything about one act: encounter pools split into weak, normal, elite and boss with each encounter's monsters and HP, " +
        "the events and ancients it can roll, the boss discovery order, how many weak fights open the act, rooms per act, the " +
        "first-run fixed order, and the map point-type roll. act is a name (Overgrowth) or index (0).")]
    public static async Task<ActResult> Act(
        CompendiumStore store,
        [Description("Act class name, id, title, or zero-based index")] string act,
        [Description(BranchDesc)] string? branch = null,
        CancellationToken ct = default)
    {
        var h = await store.GetAsync(branch: branch, ct: ct);
        var rec = (int.TryParse(act, out var idx) ? h.Data.Acts.FirstOrDefault(a => a.Index == idx) : null)
                  ?? Find(h.Data, "act", act) as ActRecord
                  ?? throw new McpException($"No act '{act}'. Acts: {string.Join(", ", h.Data.Acts.Select(a => $"{a.ClassName} (index {a.Index})"))}");
        var byName = h.Data.Encounters.ToDictionary(e => e.ClassName, StringComparer.Ordinal);
        EncounterRecord[] Pick(IEnumerable<string> names) => names.Select(n => byName.GetValueOrDefault(n)).OfType<EncounterRecord>().ToArray();
        var buckets = new Dictionary<string, EncounterRecord[]>
        {
            ["weak"] = Pick(rec.WeakEncounters), ["normal"] = Pick(rec.NormalEncounters), ["elite"] = Pick(rec.EliteEncounters), ["boss"] = Pick(rec.BossEncounters),
        };
        // summaries keep the act payload near 15 KB; the summary line already carries HP and every move with damage
        var monsters = h.Data.Monsters.Where(m => rec.Monsters.Contains(m.ClassName)).Select(Summary).ToArray();
        var events = h.Data.Events.Where(e => rec.Events.Contains(e.ClassName)).Select(Summary).ToArray();
        var ancients = h.Data.Events.Where(e => rec.Ancients.Contains(e.ClassName)).Select(Summary).ToArray();
        return new ActResult(rec, buckets, monsters, events, ancients, Source(h));
    }

    [McpServerTool(Name = "compendium_character"), Description(
        "One character with HP, gold, energy, starting deck and relics as full records, its card/relic/potion pools, and the card " +
        "pool broken down by rarity.")]
    public static async Task<CharacterResult> Character(
        CompendiumStore store,
        [Description("Character class name, id or title, e.g. Ironclad")] string name,
        [Description(BranchDesc)] string? branch = null,
        CancellationToken ct = default)
    {
        var h = await store.GetAsync(branch: branch, ct: ct);
        var rec = Find(h.Data, "character", name) as CharacterRecord
                  ?? throw new McpException($"No character '{name}'. Characters: {string.Join(", ", h.Data.Characters.Select(c => c.ClassName))}");
        var deck = rec.StartingDeck.Keys.Select(n => h.Data.Cards.FirstOrDefault(c => c.ClassName == n)).OfType<CardRecord>().ToArray();
        var relics = rec.StartingRelics.Select(n => h.Data.Relics.FirstOrDefault(r => r.ClassName == n)).OfType<RelicRecord>().ToArray();
        var pools = h.Data.Pools.Where(p => p.ClassName == rec.CardPool || p.ClassName == rec.RelicPool || p.ClassName == rec.PotionPool).ToArray();
        var byRarity = h.Data.Cards.Where(c => c.Pools.Contains(rec.CardPool ?? "")).GroupBy(c => c.Rarity ?? "?").OrderBy(g => g.Key).ToDictionary(g => g.Key, g => g.Count());
        return new CharacterResult(rec, deck, relics, pools, byRarity, Source(h));
    }

    [McpServerTool(Name = "compendium_rules"), Description(
        "Constants and switch tables for one rules topic, each cited to its source type, plus the algorithm types to read with " +
        "ref_get_type. Topics: map, acts, rewards, merchant, ascension, restsite, characters, cards, potions.")]
    public static async Task<RulesResult> Rules(
        CompendiumStore store,
        [Description("Topic name")] string topic,
        [Description(BranchDesc)] string? branch = null,
        CancellationToken ct = default)
    {
        var h = await store.GetAsync(branch: branch, ct: ct);
        var topics = h.Data.Rules.Select(t => t.Topic).ToArray();
        var t = h.Data.Rules.FirstOrDefault(t => t.Topic.Equals(topic.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new McpException($"Unknown topic '{topic}'. Topics: {string.Join(", ", topics)}");
        return new RulesResult(t, topics, Source(h));
    }

    [McpServerTool(Name = "compendium_stats"), Description(
        "Count records of one kind grouped by a facet: rarity, type, cost, character, pool, act, keyword, tag, bucket, target, " +
        "usage or deprecated. Answers 'how many rare Ironclad attacks are there' without listing them when combined with filters.")]
    public static async Task<StatsResult> Stats(
        CompendiumStore store,
        [Description("Record kind")] string kind,
        [Description("Facet to group by")] string groupBy,
        string? rarity = null, string? type = null, string? cost = null, string? character = null, string? pool = null,
        string? act = null, string? keyword = null, string? tag = null, string? bucket = null, string? target = null,
        string? usage = null, string? deprecated = null,
        [Description(BranchDesc)] string? branch = null,
        CancellationToken ct = default)
    {
        var h = await store.GetAsync(branch: branch, ct: ct);
        var k = Kind(kind);
        var facet = groupBy.Trim().ToLowerInvariant();
        if (!Facets.Contains(facet)) throw new McpException($"groupBy must be one of {string.Join(", ", Facets)}");
        var filters = Filters(rarity, type, cost, character, pool, act, keyword, tag, bucket, target, usage, deprecated);
        var records = h.Data.All.Where(r => r.Kind == k && Matches(r, filters)).ToList();
        var counts = new Dictionary<string, int>();
        foreach (var r in records)
        {
            var values = Facet(r, facet);
            if (values.Count == 0) values = ["(none)"];
            foreach (var v in values) counts[v] = counts.GetValueOrDefault(v) + 1;
        }
        return new StatsResult(k, facet, records.Count, counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).ToDictionary(kv => kv.Key, kv => kv.Value), Source(h));
    }

    [McpServerTool(Name = "compendium_refresh"), Description(
        "Rebuild the compendium cache for one branch from its decompiled reference and re-extract localization from that branch's " +
        "pck. Use after ref_refresh_decompiled or when a record looks wrong. Returns counts and every extraction warning.")]
    public static async Task<RefreshResultC> Refresh(CompendiumStore store, [Description(BranchDesc)] string? branch = null,
        CancellationToken ct = default)
    {
        var h = await store.GetAsync(force: true, branch: branch, ct: ct);
        return new RefreshResultC(h.Data.Counts, h.Data.Warnings.ToArray(), Source(h));
    }

    // ---------------------------------------------------------------- helpers

    private static CompendiumSource Source(CompendiumHandle h) =>
        new(h.Data.GameVersion ?? "?", h.Data.Branch, h.CachePath, h.Rebuilt, h.Status, Workspace.CopyrightReminder);

    private static string Kind(string kind) => KindAliases.TryGetValue(kind.Trim(), out var k)
        ? k
        : throw new McpException($"Unknown kind '{kind}'. Kinds: {string.Join(", ", KindAliases.Values.Distinct())}");

    private static ContentRecord? Find(CompendiumData data, string kind, string name)
    {
        var n = name.Trim();
        var candidates = data.All.Where(r => r.Kind == kind).ToList();
        return candidates.FirstOrDefault(r => r.ClassName.Equals(n, StringComparison.Ordinal))
               ?? candidates.FirstOrDefault(r => r.Id.Equals(n, StringComparison.OrdinalIgnoreCase))
               ?? candidates.FirstOrDefault(r => r.ClassName.Equals(n, StringComparison.OrdinalIgnoreCase))
               ?? candidates.FirstOrDefault(r => r.Id.Equals(Slug.Of(n.Replace(" ", "")), StringComparison.OrdinalIgnoreCase))
               ?? candidates.FirstOrDefault(r => string.Equals(r.Title, n, StringComparison.OrdinalIgnoreCase));
    }

    private static Dictionary<string, string> Filters(string? rarity, string? type, string? cost, string? character, string? pool, string? act,
        string? keyword, string? tag, string? bucket, string? target, string? usage, string? deprecated)
    {
        var f = new Dictionary<string, string>();
        void Add(string k, string? v) { if (!string.IsNullOrWhiteSpace(v)) f[k] = v.Trim(); }
        Add("rarity", rarity); Add("type", type); Add("cost", cost); Add("character", character); Add("pool", pool); Add("act", act);
        Add("keyword", keyword); Add("tag", tag); Add("bucket", bucket); Add("target", target); Add("usage", usage); Add("deprecated", deprecated);
        return f;
    }

    private static bool Matches(ContentRecord r, Dictionary<string, string> filters) =>
        filters.All(kv => Facet(r, kv.Key).Any(v => v.Equals(kv.Value, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Values a record has for one facet; a filter matches when any value equals it.</summary>
    private static List<string> Facet(ContentRecord r, string facet)
    {
        List<string> One(string? v) => v is null ? [] : [v];
        return (facet, r) switch
        {
            ("deprecated", _) => [r.IsDeprecated ? "true" : "false"],
            ("rarity", CardRecord c) => One(c.Rarity),
            ("rarity", RelicRecord c) => One(c.Rarity),
            ("rarity", PotionRecord c) => One(c.Rarity),
            ("type", CardRecord c) => One(c.Type),
            ("type", PowerRecord c) => One(c.Type),
            ("type", EncounterRecord c) => One(c.RoomType),
            ("type", PoolRecord c) => One(c.PoolKind),
            ("cost", CardRecord c) => c.CostIsX ? ["X"] : One(c.Cost?.ToString()),
            ("character", CardRecord c) => c.Characters,
            ("character", RelicRecord c) => c.Characters,
            ("character", PotionRecord c) => c.Characters,
            ("character", CharacterRecord c) => [c.ClassName],
            ("character", PoolRecord c) => One(c.Character),
            ("pool", CardRecord c) => c.Pools,
            ("pool", RelicRecord c) => c.Pools,
            ("pool", PotionRecord c) => c.Pools,
            ("pool", PoolRecord c) => [c.ClassName],
            ("act", EncounterRecord c) => c.Acts,
            ("act", MonsterRecord c) => c.Acts,
            ("act", EventRecord c) => c.Acts,
            ("act", ActRecord c) => [c.ClassName],
            ("keyword", CardRecord c) => c.Keywords,
            ("tag", CardRecord c) => c.Tags,
            ("tag", EncounterRecord c) => c.Tags,
            ("bucket", EncounterRecord c) => [c.Bucket],
            ("target", CardRecord c) => One(c.Target),
            ("target", PotionRecord c) => One(c.Target),
            ("usage", PotionRecord c) => One(c.Usage),
            _ => [],
        };
    }

    private static int Rank(ContentRecord r, string[] terms)
    {
        if (terms.Length == 0) return 0;
        var id = r.Id.ToLowerInvariant(); var title = r.Title?.ToLowerInvariant() ?? ""; var cls = r.ClassName.ToLowerInvariant();
        var joined = string.Join(" ", terms);
        if (title == joined || cls == joined.Replace(" ", "") || id == joined.Replace(' ', '_')) return 0;
        if (terms.All(t => title.Contains(t) || cls.Contains(t))) return 1;
        return 2;
    }

    /// <summary>One line of the facts that matter most for that kind, so search results are useful without a second call.</summary>
    private static RecordSummary Summary(ContentRecord r)
    {
        var stats = r switch
        {
            CardRecord c => $"{(c.CostIsX ? "X" : c.Cost?.ToString() ?? "?")} cost {c.Rarity} {c.Type}, target {c.Target}" +
                            (c.Keywords.Count > 0 ? $", {string.Join("/", c.Keywords)}" : "") +
                            (c.Characters.Count > 0 ? $", {string.Join("/", c.Characters)}" : c.Pools.Count > 0 ? $", {string.Join("/", c.Pools)}" : "") +
                            (c.Rendered is not null ? $"; {c.Rendered}" : (c.Vars is { Count: > 0 } ? $"; {string.Join(", ", c.Vars.Select(v => v.Name + "=" + (v.Base?.ToString() ?? "?")))}" : "")) +
                            (c.RenderedUpgraded is not null ? $" | upgraded{(c.CostUpgraded is { } cu ? $" ({cu} cost)" : "")}: {c.RenderedUpgraded}" : c.Upgrades.Count > 0 ? $"; upgrade: {string.Join(", ", c.Upgrades.Select(u => u.Target is null ? u.Raw : $"{u.Target} {(u.By >= 0 ? "+" : "")}{u.By}"))}" : ""),
            RelicRecord c => $"{c.Rarity}" + (c.Characters.Count > 0 ? $", {string.Join("/", c.Characters)}" : c.Pools.Count > 0 ? $", {string.Join("/", c.Pools)}" : "") +
                             (c.MerchantCost?.Value is { } mc && mc < 999999 ? $", shop {mc}" : "") +
                             (c.Rendered is not null ? $"; {c.Rendered}" : (c.Vars is { Count: > 0 } ? $"; {string.Join(", ", c.Vars.Select(v => v.Name + "=" + (v.Base?.ToString() ?? "?")))}" : "")),
            PotionRecord c => $"{c.Rarity}, {c.Usage}, target {c.Target}" + (c.Characters.Count > 0 ? $", {string.Join("/", c.Characters)}" : "") +
                              (c.Rendered is not null ? $"; {c.Rendered}" : (c.Vars is { Count: > 0 } ? $"; {string.Join(", ", c.Vars.Select(v => v.Name + "=" + (v.Base?.ToString() ?? "?")))}" : "")),
            PowerRecord c => $"{c.Type}, {c.StackType}" + (c.AllowNegative ? ", allows negative" : "") + (c.Rendered is not null ? $"; {c.Rendered}" : ""),
            MonsterRecord c => $"HP {c.MinHp}-{c.MaxHp}; moves: {string.Join(", ", c.Moves.Select(m => (m.Title ?? m.StateId) + "(" + string.Join("+", m.Intents.Select(i => i.Kind + (i.Amount is { } a ? " " + a : "") + (i.Repeat is { } rp ? "x" + rp : ""))) + ")"))}" +
                               (c.Acts.Count > 0 ? $"; {string.Join("/", c.Acts)}" : "") + (c.Ai?.Summary is { } ai ? $"; ai: {ai}" : ""),
            EncounterRecord c => $"{c.Bucket} ({c.RoomType}), monsters: {string.Join(", ", c.Monsters)}" + (c.Acts.Count > 0 ? $"; {string.Join("/", c.Acts)}" : "") + (c.Tags.Count > 0 ? $"; tags {string.Join("/", c.Tags)}" : ""),
            EventRecord c => (c.IsAncient ? "ancient" : c.IsShared ? "shared event" : "event") + (c.Acts.Count > 0 ? $" in {string.Join("/", c.Acts)}" : "") + $", {c.Options.Count} options" + (c.Encounter is not null ? $", fight {c.Encounter}" : ""),
            CharacterRecord c => $"HP {c.StartingHp}, gold {c.StartingGold}, energy {c.MaxEnergy}, deck {c.StartingDeck.Values.Sum()} cards, relics {string.Join("/", c.StartingRelics)}",
            ActRecord c => $"index {c.Index}, {c.BaseNumberOfRooms} rooms, first {c.NumberOfWeakEncounters} fights weak; {c.WeakEncounters.Count} weak / {c.NormalEncounters.Count} normal / {c.EliteEncounters.Count} elite / {c.BossEncounters.Count} boss",
            PoolRecord c => $"{c.PoolKind} pool, {c.Members.Count} members" + (c.Character is not null ? $", {c.Character}" : ""),
            _ => r.Rendered ?? (r.Vars is { Count: > 0 } ? string.Join(", ", r.Vars.Select(v => v.Name + "=" + (v.Base?.ToString() ?? "?"))) : ""),
        };
        if (r.IsDeprecated) stats = "DEPRECATED; " + stats;
        return new RecordSummary(r.Kind, r.Id, r.ClassName, r.Title, stats, r.SourceType);
    }

    /// <summary>Markdown primer assembled from the records, never hand-written, so it cannot drift from the data.</summary>
    public static string BuildOverview(CompendiumData d)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Slay the Spire 2 vanilla compendium ({d.GameVersion}, branch {d.Branch})");
        sb.AppendLine();
        sb.AppendLine("Counts: " + string.Join(", ", d.Counts.Select(kv => $"{kv.Value} {kv.Key}s")) + ".");
        sb.AppendLine("Ids are upper snake case of the class name; a mod's ids get the BaseLib prefix on top. Use compendium_get for any record, compendium_act for an act's pools, compendium_rules for constants, ref_get_type for behaviour.");
        sb.AppendLine();

        sb.AppendLine("## Characters");
        foreach (var c in d.Characters.Where(c => c.IsPlayable && !c.IsDeprecated && c.ClassName != "RandomCharacter"))
        {
            var poolSize = d.Pools.FirstOrDefault(p => p.ClassName == c.CardPool)?.Members.Count ?? 0;
            var deck = string.Join(", ", c.StartingDeck.Select(kv => $"{kv.Value}x {kv.Key}"));
            sb.AppendLine($"- **{c.Title ?? c.ClassName}** ({c.ClassName}): {c.StartingHp} HP, {c.StartingGold} gold, {c.MaxEnergy} energy" +
                          (c.OrbSlots > 0 ? $", {c.OrbSlots} orb slots" : "") + $"; starts with {deck}; relic {string.Join("/", c.StartingRelics)}; {poolSize} cards in {c.CardPool}" +
                          (c.UnlocksAfterRunAs is not null ? $"; unlocks after a run as {c.UnlocksAfterRunAs}" : "") + ".");
        }
        sb.AppendLine();

        sb.AppendLine("## Acts");
        foreach (var a in d.Acts.Where(a => !a.IsDeprecated))
        {
            var bosses = string.Join(", ", a.BossDiscoveryOrder.Select(b => d.Encounters.FirstOrDefault(e => e.ClassName == b)?.Title ?? b));
            sb.AppendLine($"- **{a.Title ?? a.ClassName}** (index {a.Index}{(a.IsDefault ? ", default" : "")}): {a.BaseNumberOfRooms} rooms (one fewer in multiplayer); the first {a.NumberOfWeakEncounters} monster rooms draw from the weak pool. " +
                          $"Pools: {a.WeakEncounters.Count} weak, {a.NormalEncounters.Count} normal, {a.EliteEncounters.Count} elite, {a.BossEncounters.Count} boss; bosses in discovery order: {bosses}. " +
                          $"{a.Events.Count} act events, ancients: {string.Join("/", a.Ancients)}. Map roll: {a.MapPointTypes}");
        }
        sb.AppendLine();

        sb.AppendLine("## Placement rules (constants; cite the type for the algorithm)");
        AppendRule(sb, d, "acts", "ActModel", "NumberOfWeakEncounters", "default weak fights per act");
        AppendRule(sb, d, "map", "StandardActMap", "maxElites", "elite encounters drawn per act");
        AppendRule(sb, d, "map", "StandardActMap", "_mapWidth", "map columns");
        AppendRule(sb, d, "map", "StandardActMap", "_iterations", "path-laying iterations");
        AppendRule(sb, d, "map", "MapPointTypeCounts", "NumOfElites", "elite nodes on the map");
        AppendRule(sb, d, "map", "MapPointTypeCounts", "NumOfShops", "shop nodes on the map");
        AppendRule(sb, d, "map", "MapPointTypeCounts", "StandardRandomUnknownCount", "unknown (?) nodes");
        foreach (var name in new[] { "_lowerMapPointRestrictions", "_upperMapPointRestrictions", "_parentMapPointRestrictions", "_siblingPointTypeRestrictions" })
            AppendRule(sb, d, "map", "StandardActMap", name, null);
        AppendRule(sb, d, "map", "UnknownMapPointOdds", "baseMonsterOdds", "? node becomes a fight");
        AppendRule(sb, d, "map", "UnknownMapPointOdds", "baseTreasureOdds", "? node becomes treasure");
        AppendRule(sb, d, "map", "UnknownMapPointOdds", "baseShopOdds", "? node becomes a shop");
        foreach (var name in new[] { "regularCommonOdds", "regularUncommonOdds", "RegularRareOdds", "EliteCommonOdds", "eliteUncommonOdds", "EliteRareOdds", "bossRareOdds", "ShopCommonOdds", "shopUncommonOdds", "ShopRareOdds", "RarityGrowth" })
            AppendRule(sb, d, "rewards", "CardRarityOdds", name, null);
        AppendRule(sb, d, "rewards", "PotionRewardOdds", "_basePotionRewardOdds", "base potion drop odds");
        AppendRule(sb, d, "rewards", "PotionRewardOdds", "eliteBonus", "extra potion odds after elites");
        AppendRule(sb, d, "rewards", "EncounterModel", "MinGoldReward", "gold per room type");
        AppendRule(sb, d, "rewards", "EncounterModel", "MaxGoldReward", null);
        AppendRule(sb, d, "merchant", "MerchantCardEntry", "GetCost", "card prices by rarity (colorless x1.15, then +-5%)");
        AppendRule(sb, d, "merchant", "MerchantPotionEntry", "GetCost", "potion prices by rarity");
        AppendRule(sb, d, "merchant", "RelicModel", "MerchantCost", "relic prices by rarity (+-15%)");
        AppendRule(sb, d, "merchant", "MerchantCardRemovalEntry", "BaseCost", "card removal");
        AppendRule(sb, d, "merchant", "MerchantCardRemovalEntry", "PriceIncrease", "removal price growth");
        sb.AppendLine();

        sb.AppendLine("## Card pools");
        foreach (var p in d.Pools.Where(p => p.PoolKind == "card" && !p.IsDeprecated).OrderByDescending(p => p.Members.Count))
        {
            var members = d.Cards.Where(c => c.Pools.Contains(p.ClassName)).ToList();
            var byRarity = string.Join(", ", members.GroupBy(c => c.Rarity ?? "?").OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} {g.Key}"));
            sb.AppendLine($"- {p.ClassName}{(p.Character is not null ? $" ({p.Character})" : "")}: {members.Count} cards; {byRarity}.");
        }
        sb.AppendLine();

        sb.AppendLine("## Glossary");
        sb.AppendLine("Records carry `rendered` text (templates with vars substituted, bbcode stripped; unresolved placeholders stay in braces and are listed in `unrendered`). Cards also carry `renderedUpgraded`. Monsters carry `ai` (move state machine) with a one-line `summary`.");
        foreach (var (name, entries) in d.Glossary)
            sb.AppendLine($"- {name}: {string.Join(", ", entries.Select(e => e.Title ?? e.Id))}");
        sb.AppendLine();
        sb.AppendLine("## Enums");
        sb.AppendLine("CardType: " + string.Join("/", d.Cards.Select(c => c.Type).Where(t => t is not null).Distinct()) +
                      "; CardRarity: " + string.Join("/", d.Cards.Select(c => c.Rarity).Where(t => t is not null).Distinct()) +
                      "; TargetType: " + string.Join("/", d.Cards.Select(c => c.Target).Where(t => t is not null).Distinct()) +
                      "; CardKeyword: " + string.Join("/", d.Cards.SelectMany(c => c.Keywords).Distinct()) +
                      "; RelicRarity: " + string.Join("/", d.Relics.Select(c => c.Rarity).Where(t => t is not null).Distinct()) +
                      "; PotionRarity: " + string.Join("/", d.Potions.Select(c => c.Rarity).Where(t => t is not null).Distinct()) +
                      "; EncounterTag: " + string.Join("/", d.Encounters.SelectMany(c => c.Tags).Distinct()) + ".");
        if (d.Warnings.Count > 0) sb.AppendLine().AppendLine($"{d.Warnings.Count} extraction warnings; compendium_refresh lists them.");
        // AppendLine emits the platform newline; keep the primer LF-only so it reads the same through every client
        return sb.ToString().Replace("\r\n", "\n");
    }

    private static void AppendRule(StringBuilder sb, CompendiumData d, string topic, string type, string member, string? label)
    {
        var m = d.Rules.FirstOrDefault(t => t.Topic == topic)?.Members.FirstOrDefault(x => x.Type == type && x.Member == member);
        if (m is null) return;
        var value = m.Arms is { Count: > 0 } ? string.Join("; ", m.Arms) : m.Number?.ToString() ?? m.Value;
        sb.AppendLine($"- {type}.{member}{(label is null ? "" : $" ({label})")}: {value}");
    }
}

/// <summary>The overview as a pinnable resource, for clients that attach resources to every session.</summary>
[McpServerResourceType]
public static class CompendiumResources
{
    [McpServerResource(UriTemplate = "compendium://overview", Name = "compendium-overview", MimeType = "text/markdown"), Description(
        "Markdown primer on the vanilla game: characters, acts, encounter buckets, placement rules, pools and glossary.")]
    public static async Task<string> Overview(CompendiumStore store, CancellationToken ct = default)
    {
        var h = await store.GetAsync(ct: ct);
        return CompendiumTools.BuildOverview(h.Data);
    }
}
