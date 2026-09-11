using System.Text.Json.Serialization;

namespace Sts2DevMcp.Compendium;

/// <summary>
/// A number read from the decompiled source. Most values are plain literals; anything wrapped in
/// <c>AscensionHelper.GetValueIfAscension(level, a, b)</c> keeps both branches so the agent sees the normal value
/// and the ascension value. <see cref="Raw"/> is always the exact expression text so nothing is lost when the
/// extractor cannot reduce it.
/// </summary>
public sealed class NumberValue
{
    /// <summary>Value without ascension, or the literal value when no ascension is involved.</summary>
    public decimal? Value { get; set; }
    /// <summary>Ascension level name that changes the value, if any.</summary>
    public string? Ascension { get; set; }
    /// <summary>Value when that ascension level is active.</summary>
    public decimal? AscensionValue { get; set; }
    /// <summary>Exact source expression.</summary>
    public string Raw { get; set; } = "";

    public override string ToString() => Ascension is null
        ? (Value?.ToString() ?? Raw)
        : $"{Value} ({AscensionValue} at {Ascension})";
}

/// <summary>One localization-driven variable a card, relic, potion, power or event declares in <c>CanonicalVars</c>.</summary>
public sealed class DynamicVarRecord
{
    /// <summary>Var class without the generic argument, e.g. <c>DamageVar</c>, <c>PowerVar</c>, <c>DynamicVar</c>.</summary>
    public string Kind { get; set; } = "";
    /// <summary>Name the description template references in braces, e.g. <c>Damage</c> or <c>StrengthPower</c>.</summary>
    public string Name { get; set; } = "";
    /// <summary>For <c>PowerVar&lt;T&gt;</c>, the power class; null otherwise.</summary>
    public string? Power { get; set; }
    public NumberValue? Base { get; set; }
    /// <summary>ValueProp flags passed to damage and block vars, e.g. <c>Move</c>.</summary>
    public string? Props { get; set; }
    public string Raw { get; set; } = "";
}

/// <summary>One statement in a card's <c>OnUpgrade</c>. Recognised shapes are structured; everything else keeps the raw statement.</summary>
public sealed class UpgradeRecord
{
    /// <summary>Var name (resolved through DynamicVarSet accessors) or <c>EnergyCost</c>; null when unrecognised.</summary>
    public string? Target { get; set; }
    public decimal? By { get; set; }
    /// <summary>Keyword change for non-numeric upgrades, e.g. <c>+Innate</c> or <c>-Ethereal</c>.</summary>
    public string? Change { get; set; }
    public string Raw { get; set; } = "";
}

/// <summary>Fields shared by every content record.</summary>
public abstract class ContentRecord
{
    public string Kind { get; set; } = "";
    /// <summary>Model id the game uses (upper snake case of the class name).</summary>
    public string Id { get; set; } = "";
    public string ClassName { get; set; } = "";
    /// <summary>Namespace-qualified type, for <c>ref_get_type</c>.</summary>
    public string SourceType { get; set; } = "";
    /// <summary>File path relative to the decompiled reference root.</summary>
    public string SourceFile { get; set; } = "";
    /// <summary>Direct base class; differs from the kind's root model when the game uses an intermediate base.</summary>
    public string? BaseClass { get; set; }
    public string? Title { get; set; }
    public string? Description { get; set; }
    /// <summary>
    /// <see cref="Description"/> with every placeholder the extractor could resolve substituted from <see cref="Vars"/> and
    /// bbcode stripped, e.g. "Deal 6 damage." Placeholders left in braces need runtime state (calculated vars, stack
    /// amounts) and are listed in <see cref="Unrendered"/>. Empty vanilla descriptions (curses, statuses) become their
    /// keyword names.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Rendered { get; set; }
    /// <summary>Placeholder names that could not be substituted in <see cref="Rendered"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Unrendered { get; set; }
    /// <summary>Every other flat localization field for this id, e.g. <c>flavor</c>, <c>smartDescription</c>, <c>loss</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Text { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DynamicVarRecord>? Vars { get; set; }
    /// <summary>Other short overridden properties, name to compact expression text, for anything the typed fields do not cover.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Props { get; set; }
    /// <summary>Class name contains Deprecated or the model lives in a deprecated pool; still playable data but not offered in runs.</summary>
    public bool IsDeprecated { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Warnings { get; set; }

    public void Warn(string message) => (Warnings ??= []).Add(message);
}

public sealed class CardRecord : ContentRecord
{
    public int? Cost { get; set; }
    public bool CostIsX { get; set; }
    public string? Type { get; set; }
    public string? Rarity { get; set; }
    public string? Target { get; set; }
    public List<string> Keywords { get; set; } = [];
    public List<string> Tags { get; set; } = [];
    public List<UpgradeRecord> Upgrades { get; set; } = [];
    /// <summary>Description rendered after applying <see cref="Upgrades"/> once (the "+" card); null when the card cannot upgrade.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RenderedUpgraded { get; set; }
    /// <summary>Energy cost of the upgraded card when an upgrade changes it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CostUpgraded { get; set; }
    public int? MaxUpgradeLevel { get; set; }
    public int? StarCost { get; set; }
    public bool GainsBlock { get; set; }
    public bool ShowInLibrary { get; set; } = true;
    /// <summary>Card pool classes that list this card.</summary>
    public List<string> Pools { get; set; } = [];
    /// <summary>Characters whose card pool includes this card; empty for colorless, curse, status and other shared pools.</summary>
    public List<string> Characters { get; set; } = [];
    /// <summary>Characters whose starting deck contains this card.</summary>
    public List<string> StarterFor { get; set; } = [];
}

public sealed class RelicRecord : ContentRecord
{
    public string? Rarity { get; set; }
    /// <summary>Base shop price from the rarity table, or the overridden value; shops then vary it by plus or minus fifteen percent.</summary>
    public NumberValue? MerchantCost { get; set; }
    public List<string> Pools { get; set; } = [];
    public List<string> Characters { get; set; } = [];
    public List<string> StarterFor { get; set; } = [];
}

public sealed class PotionRecord : ContentRecord
{
    public string? Rarity { get; set; }
    public string? Usage { get; set; }
    public string? Target { get; set; }
    public List<string> Pools { get; set; } = [];
    public List<string> Characters { get; set; } = [];
}

public sealed class PowerRecord : ContentRecord
{
    /// <summary>Buff or Debuff.</summary>
    public string? Type { get; set; }
    public string? StackType { get; set; }
    public string? InstanceType { get; set; }
    public bool AllowNegative { get; set; }
}

public sealed class MonsterMoveRecord
{
    /// <summary>State id passed to <c>MoveState</c>, e.g. <c>TACKLE_MOVE</c>.</summary>
    public string StateId { get; set; } = "";
    /// <summary>Localized move name from the bestiary table, when the key exists.</summary>
    public string? Title { get; set; }
    public List<IntentRecord> Intents { get; set; } = [];
}

public sealed class IntentRecord
{
    /// <summary>Intent class without the suffix, e.g. <c>SingleAttack</c>, <c>MultiAttack</c>, <c>Status</c>, <c>Buff</c>.</summary>
    public string Kind { get; set; } = "";
    /// <summary>Damage or count when the argument reduces to a number, including its ascension variant.</summary>
    public NumberValue? Amount { get; set; }
    /// <summary>Hit count for multi-attacks.</summary>
    public NumberValue? Repeat { get; set; }
    public string Raw { get; set; } = "";
}

/// <summary>One state of a monster's move state machine as built in <c>GenerateMoveStateMachine</c>.</summary>
public sealed class MonsterAiState
{
    public string Id { get; set; } = "";
    /// <summary><c>move</c> performs intents, <c>random</c> picks a weighted branch, <c>conditional</c> takes the first branch whose condition holds.</summary>
    public string Kind { get; set; } = "";
    /// <summary>State entered after this one (<c>FollowUpState</c>); null when the state has no fixed successor.</summary>
    public string? FollowUp { get; set; }
    /// <summary>The move must be performed once before an override can transition away from it.</summary>
    public bool MustPerformOnce { get; set; }
    /// <summary>Branches of random and conditional states in declaration order.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<MonsterAiBranch>? Branches { get; set; }
}

/// <summary>A branch of a random or conditional state.</summary>
public sealed class MonsterAiBranch
{
    /// <summary>Target state id.</summary>
    public string State { get; set; } = "";
    /// <summary>Relative weight of a random branch when it is a literal; default 1.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Weight { get; set; }
    /// <summary>Weight expression when it is computed at runtime (a lambda), compacted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WeightRaw { get; set; }
    /// <summary>MoveRepeatType: CanRepeatForever (default), CannotRepeat, UseOnlyOnce, CanRepeatXTimes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Repeat { get; set; }
    /// <summary>Consecutive picks allowed for CanRepeatXTimes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxTimes { get; set; }
    /// <summary>Branch is skipped while its state is among the last N moves.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Cooldown { get; set; }
    /// <summary>Predicate of a conditional branch, compacted source; null for the unconditional fallback.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Condition { get; set; }
}

/// <summary>A place outside the state machine where the monster forces a state, e.g. on a hook when hp drops.</summary>
public sealed class MonsterAiOverride
{
    /// <summary>Method containing the call, e.g. <c>AfterDamageReceived</c>.</summary>
    public string Method { get; set; } = "";
    /// <summary>Forced state id, when it resolved.</summary>
    public string? State { get; set; }
    /// <summary>Nearest enclosing <c>if</c> condition, compacted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Condition { get; set; }
    public string Raw { get; set; } = "";
}

/// <summary>Move selection of a monster: the state graph plus a one-line reading of it.</summary>
public sealed class MonsterAi
{
    /// <summary>Starting state id; "A | B" when the game picks between states at spawn (see <see cref="InitialStateRaw"/>).</summary>
    public string? InitialState { get; set; }
    /// <summary>The selecting expression when the initial state is not a single fixed state.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InitialStateRaw { get; set; }
    public List<MonsterAiState> States { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<MonsterAiOverride>? Overrides { get; set; }
    /// <summary>Human-readable graph: "start RAND; RAND -> Tackle [TACKLE] (w=1, cannot repeat) | ...; TACKLE -> RAND".</summary>
    public string? Summary { get; set; }
}

public sealed class MonsterRecord : ContentRecord
{
    public NumberValue? MinHp { get; set; }
    public NumberValue? MaxHp { get; set; }
    public List<MonsterMoveRecord> Moves { get; set; } = [];
    /// <summary>Move-selection state machine; null when the monster has no <c>GenerateMoveStateMachine</c> of its own.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MonsterAi? Ai { get; set; }
    /// <summary>Encounter classes that can spawn this monster.</summary>
    public List<string> Encounters { get; set; } = [];
    public List<string> Acts { get; set; } = [];
}

public sealed class EncounterRecord : ContentRecord
{
    public string? RoomType { get; set; }
    public bool IsWeak { get; set; }
    /// <summary>weak, normal, elite, boss, or event (encounters only reachable through an event).</summary>
    public string Bucket { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public List<string> Monsters { get; set; } = [];
    public List<string> Acts { get; set; } = [];
    public NumberValue? MinGold { get; set; }
    public NumberValue? MaxGold { get; set; }
}

public sealed class EventOptionRecord
{
    public string Key { get; set; } = "";
    public string? Title { get; set; }
    public string? Description { get; set; }
}

public sealed class EventPageRecord
{
    public string Key { get; set; } = "";
    public string? Description { get; set; }
}

public sealed class EventRecord : ContentRecord
{
    public bool IsAncient { get; set; }
    /// <summary>Listed in ModelDb's shared events rather than in one act.</summary>
    public bool IsShared { get; set; }
    public List<string> Acts { get; set; } = [];
    /// <summary>Encounter class the event can start, from <c>CanonicalEncounter</c>.</summary>
    public string? Encounter { get; set; }
    public List<EventOptionRecord> Options { get; set; } = [];
    public List<EventPageRecord> Pages { get; set; } = [];
}

public sealed class CharacterRecord : ContentRecord
{
    public int? StartingHp { get; set; }
    public int? StartingGold { get; set; }
    public int? MaxEnergy { get; set; }
    public int? OrbSlots { get; set; }
    public string? Gender { get; set; }
    public string? CardPool { get; set; }
    public string? RelicPool { get; set; }
    public string? PotionPool { get; set; }
    /// <summary>Card class to count, e.g. StrikeIronclad: 5.</summary>
    public Dictionary<string, int> StartingDeck { get; set; } = new();
    public List<string> StartingRelics { get; set; } = [];
    public List<string> StartingPotions { get; set; } = [];
    public string? UnlocksAfterRunAs { get; set; }
    public bool IsPlayable { get; set; } = true;
}

public sealed class ActRecord : ContentRecord
{
    public int? Index { get; set; }
    public bool IsDefault { get; set; }
    /// <summary>How many of the first monster rooms draw from the weak pool.</summary>
    public int? NumberOfWeakEncounters { get; set; }
    public int? BaseNumberOfRooms { get; set; }
    public List<string> WeakEncounters { get; set; } = [];
    public List<string> NormalEncounters { get; set; } = [];
    public List<string> EliteEncounters { get; set; } = [];
    public List<string> BossEncounters { get; set; } = [];
    public List<string> BossDiscoveryOrder { get; set; } = [];
    public List<string> Events { get; set; } = [];
    public List<string> Ancients { get; set; } = [];
    public List<string> Monsters { get; set; } = [];
    /// <summary>Encounter order forced on a profile's very first run, from <c>ApplyActDiscoveryOrderModifications</c>.</summary>
    public List<string> FirstRunFixedOrder { get; set; } = [];
    /// <summary>Body of <c>GetMapPointTypes</c>: how many rest sites and unknown rooms the map rolls.</summary>
    public string? MapPointTypes { get; set; }
}

public sealed class PoolRecord : ContentRecord
{
    /// <summary>card, relic or potion.</summary>
    public string PoolKind { get; set; } = "";
    public string? EnergyColorName { get; set; }
    public bool IsColorless { get; set; }
    /// <summary>Character that owns this pool, if any.</summary>
    public string? Character { get; set; }
    public List<string> Members { get; set; } = [];
}

/// <summary>Orbs, enchantments, afflictions and modifiers: light records with text, vars and props only.</summary>
public sealed class MiscRecord : ContentRecord
{
}

/// <summary>One constant, property or method value pulled from a rule-bearing type.</summary>
public sealed class RuleMember
{
    public string Type { get; set; } = "";
    public string Member { get; set; } = "";
    /// <summary>field, property, method or enum.</summary>
    public string MemberKind { get; set; } = "";
    /// <summary>Compact source expression.</summary>
    public string Value { get; set; } = "";
    public NumberValue? Number { get; set; }
    /// <summary>Flattened switch arms when the value is a switch expression.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Arms { get; set; }
    /// <summary>Doc comment on the member, when the decompiler kept one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Doc { get; set; }
}

public sealed class RuleTopic
{
    public string Topic { get; set; } = "";
    public string Summary { get; set; } = "";
    /// <summary>Types whose constants were extracted.</summary>
    public List<string> Types { get; set; } = [];
    /// <summary>Types that hold the algorithm itself; read them with ref_get_type, they are deliberately not summarised.</summary>
    public Dictionary<string, string> AlgorithmTypes { get; set; } = new();
    public List<RuleMember> Members { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Text { get; set; }
}

public sealed class GlossaryEntry
{
    public string Id { get; set; } = "";
    public string? Title { get; set; }
    public string? Description { get; set; }
}

/// <summary>The whole extracted database for one decompiled game version.</summary>
public sealed class CompendiumData
{
    public string ExtractorVersion { get; set; } = "";
    public string Branch { get; set; } = "";
    public string? Tag { get; set; }
    public string? GameVersion { get; set; }
    public string? GameCommit { get; set; }
    public string BuiltAt { get; set; } = "";
    public string SourceRoot { get; set; } = "";
    public bool LocalizationLoaded { get; set; }
    public Dictionary<string, int> Counts { get; set; } = new();
    public List<CardRecord> Cards { get; set; } = [];
    public List<RelicRecord> Relics { get; set; } = [];
    public List<PotionRecord> Potions { get; set; } = [];
    public List<PowerRecord> Powers { get; set; } = [];
    public List<MonsterRecord> Monsters { get; set; } = [];
    public List<EncounterRecord> Encounters { get; set; } = [];
    public List<EventRecord> Events { get; set; } = [];
    public List<CharacterRecord> Characters { get; set; } = [];
    public List<ActRecord> Acts { get; set; } = [];
    public List<PoolRecord> Pools { get; set; } = [];
    public List<MiscRecord> Orbs { get; set; } = [];
    public List<MiscRecord> Enchantments { get; set; } = [];
    public List<MiscRecord> Afflictions { get; set; } = [];
    public List<MiscRecord> Modifiers { get; set; } = [];
    public List<RuleTopic> Rules { get; set; } = [];
    /// <summary>keywords, concepts (hover tips such as Block, Channel, Stun), intents and ascension levels with their in-game text.</summary>
    public Dictionary<string, List<GlossaryEntry>> Glossary { get; set; } = new();
    public List<string> Warnings { get; set; } = [];

    /// <summary>Every content record regardless of kind.</summary>
    [JsonIgnore]
    public IEnumerable<ContentRecord> All => Cards.Cast<ContentRecord>()
        .Concat(Relics).Concat(Potions).Concat(Powers).Concat(Monsters).Concat(Encounters).Concat(Events)
        .Concat(Characters).Concat(Acts).Concat(Pools).Concat(Orbs).Concat(Enchantments).Concat(Afflictions).Concat(Modifiers);
}
