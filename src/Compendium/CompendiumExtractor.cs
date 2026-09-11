using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sts2DevMcp.Compendium;

/// <summary>
/// Walks the decompiled <c>MegaCrit.Sts2.Core.Models.*</c> namespaces once and turns every concrete model into a
/// structured record, then joins the pool, act, character and localization relations. Extraction is per record and
/// never fatal: a shape the extractor does not recognise lands in <c>Warnings</c> with its raw text so the record
/// count always equals the model count and gaps stay visible.
/// </summary>
public sealed partial class CompendiumExtractor
{
    /// <summary>Bump when the output shape or extraction rules change so stale caches are rebuilt.</summary>
    public const string Version = "4";

    private static readonly string[] ModelNamespacePrefixes = ["MegaCrit.Sts2.Core.Models"];
    private static readonly string[] ExtraNamespaces =
    [
        "MegaCrit.Sts2.Core.Map", "MegaCrit.Sts2.Core.Odds", "MegaCrit.Sts2.Core.Helpers", "MegaCrit.Sts2.Core.Rewards",
        "MegaCrit.Sts2.Core.Runs", "MegaCrit.Sts2.Core.Entities.Merchant", "MegaCrit.Sts2.Core.Entities.RestSite",
        "MegaCrit.Sts2.Core.Entities.Ascension", "MegaCrit.Sts2.Core.Localization.DynamicVars", "MegaCrit.Sts2.Core.Entities.Cards",
    ];

    /// <summary>Overridden properties that are presentation, not rules; skipped when collecting <c>Props</c>.</summary>
    [GeneratedRegex("Sfx|Vfx|Path|Color|Anim|HoverTip|Asset|Portrait|Icon|Bgm|Skin|Spine|Music|Ambient|Resource|Scene|Slots|Camera|Bank|Shader|Font|Label|Offset|Scale|Delay|Track|Visible|Fade", RegexOptions.IgnoreCase)]
    private static partial Regex NoisyProp();

    [GeneratedRegex(@"^([A-Z0-9_]+)\.pages\.([A-Za-z0-9_]+)\.options\.([A-Za-z0-9_]+)\.(title|description)$")]
    private static partial Regex OptionKey();

    [GeneratedRegex(@"^([A-Z0-9_]+)\.pages\.([A-Za-z0-9_.]+)\.description$")]
    private static partial Regex PageKey();

    private readonly string _sts2Root;
    private readonly string _referenceRoot;
    private readonly Dictionary<string, ParsedClass> _byName = new(StringComparer.Ordinal);
    private readonly List<ParsedClass> _classes = [];
    private readonly Dictionary<string, string> _varAccessors = new(StringComparer.Ordinal);
    private readonly CompendiumData _data = new();

    /// <param name="sts2Root">The <c>decompiled/&lt;branch&gt;/sts2</c> folder.</param>
    /// <param name="referenceRoot">The <c>decompiled</c> folder, so source paths are relative to the reference repo.</param>
    public CompendiumExtractor(string sts2Root, string referenceRoot)
    {
        _sts2Root = sts2Root;
        _referenceRoot = referenceRoot;
    }

    public CompendiumData Extract(LocalizationTables loc)
    {
        Index();
        ReadVarAccessors();

        foreach (var cls in _classes.Where(c => IsModelNamespace(c.Namespace) && !c.IsAbstract && !c.Name.StartsWith("Mock", StringComparison.Ordinal)))
        {
            try { Classify(cls); }
            catch (Exception ex) { _data.Warnings.Add($"{cls.FullName}: {ex.GetType().Name}: {ex.Message}"); }
        }

        LinkPools();
        LinkActs();
        LinkSharedLists();
        JoinLocalization(loc);
        RenderTexts(loc);
        foreach (var m in _data.Monsters.Where(m => m.Ai is not null)) m.Ai!.Summary = AiSummary(m);
        ExtractRules(loc);
        BuildGlossary(loc);

        foreach (var list in new IEnumerable<ContentRecord>[] { _data.Cards, _data.Relics, _data.Potions, _data.Powers, _data.Monsters, _data.Encounters, _data.Events, _data.Characters, _data.Pools, _data.Orbs, _data.Enchantments, _data.Afflictions, _data.Modifiers })
            foreach (var r in list) if (r.Warnings is { Count: > 0 }) _data.Warnings.Add($"{r.Kind} {r.ClassName}: {string.Join("; ", r.Warnings)}");

        _data.Cards.Sort(ById); _data.Relics.Sort(ById); _data.Potions.Sort(ById); _data.Powers.Sort(ById); _data.Monsters.Sort(ById);
        _data.Encounters.Sort(ById); _data.Events.Sort(ById); _data.Characters.Sort(ById); _data.Pools.Sort(ById);
        _data.Orbs.Sort(ById); _data.Enchantments.Sort(ById); _data.Afflictions.Sort(ById); _data.Modifiers.Sort(ById);
        _data.Acts.Sort((a, b) => (a.Index ?? 99).CompareTo(b.Index ?? 99));

        _data.Counts = new Dictionary<string, int>
        {
            ["card"] = _data.Cards.Count, ["relic"] = _data.Relics.Count, ["potion"] = _data.Potions.Count, ["power"] = _data.Powers.Count,
            ["monster"] = _data.Monsters.Count, ["encounter"] = _data.Encounters.Count, ["event"] = _data.Events.Count(e => !e.IsAncient),
            ["ancient"] = _data.Events.Count(e => e.IsAncient), ["character"] = _data.Characters.Count, ["act"] = _data.Acts.Count,
            ["pool"] = _data.Pools.Count, ["orb"] = _data.Orbs.Count, ["enchantment"] = _data.Enchantments.Count,
            ["affliction"] = _data.Afflictions.Count, ["modifier"] = _data.Modifiers.Count,
        };
        _data.ExtractorVersion = Version;
        _data.LocalizationLoaded = !loc.IsEmpty;
        return _data;
    }

    private static int ById(ContentRecord a, ContentRecord b) => string.CompareOrdinal(a.Id, b.Id);

    private static bool IsModelNamespace(string ns) =>
        ModelNamespacePrefixes.Any(p => ns.StartsWith(p + ".", StringComparison.Ordinal)) &&
        !ns.EndsWith(".Mocks", StringComparison.Ordinal) && !ns.EndsWith(".Mock", StringComparison.Ordinal);

    // ---------------------------------------------------------------- indexing

    /// <summary>Parses every file in the model namespaces plus the rule-bearing namespaces and resolves parent links.</summary>
    private void Index()
    {
        var dirs = Directory.EnumerateDirectories(_sts2Root)
            .Where(d =>
            {
                var name = Path.GetFileName(d);
                return ModelNamespacePrefixes.Any(p => name == p || name.StartsWith(p + ".", StringComparison.Ordinal)) || ExtraNamespaces.Contains(name);
            })
            .OrderBy(d => d, StringComparer.Ordinal);

        foreach (var dir in dirs)
        {
            var ns = Path.GetFileName(dir);
            if (ns.EndsWith(".Mocks", StringComparison.Ordinal) || ns.EndsWith(".Mock", StringComparison.Ordinal)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.cs"))
            {
                var rel = Path.GetRelativePath(_referenceRoot, file).Replace('\\', '/');
                foreach (var cls in Syntax.Parse(file, rel))
                {
                    _classes.Add(cls);
                    // the first definition wins; models are indexed before the extra namespaces because Models sorts first
                    _byName.TryAdd(cls.Name, cls);
                }
            }
        }
        foreach (var cls in _classes)
            if (cls.BaseName is { } b && _byName.TryGetValue(b, out var parent) && parent != cls) cls.Parent = parent;
    }

    /// <summary>DynamicVarSet exposes typed accessors like <c>Vulnerable => _vars["VulnerablePower"]</c>; upgrades use the accessor name.</summary>
    private void ReadVarAccessors()
    {
        if (!_byName.TryGetValue("DynamicVarSet", out var set)) return;
        foreach (var p in set.Decl.Members.OfType<PropertyDeclarationSyntax>())
        {
            var expr = Syntax.ValueExpr(p);
            var key = expr?.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>().FirstOrDefault()?.ArgumentList.Arguments.FirstOrDefault()?.Expression;
            if (Syntax.Str(key) is { } k) _varAccessors[p.Identifier.Text] = k;
        }
    }

    // ---------------------------------------------------------------- classification

    private void Classify(ParsedClass cls)
    {
        if (cls.Derives("CardModel")) _data.Cards.Add(Fill(cls, Card(cls)));
        else if (cls.Derives("RelicModel")) _data.Relics.Add(Fill(cls, Relic(cls)));
        else if (cls.Derives("PotionModel")) _data.Potions.Add(Fill(cls, Potion(cls)));
        else if (cls.Derives("PowerModel")) _data.Powers.Add(Fill(cls, Power(cls)));
        else if (cls.Derives("MonsterModel")) _data.Monsters.Add(Fill(cls, Monster(cls)));
        else if (cls.Derives("EncounterModel")) _data.Encounters.Add(Fill(cls, Encounter(cls)));
        else if (cls.Derives("EventModel")) _data.Events.Add(Fill(cls, Event(cls)));
        else if (cls.Derives("CharacterModel")) _data.Characters.Add(Fill(cls, Character(cls)));
        else if (cls.Derives("ActModel")) _data.Acts.Add(Fill(cls, Act(cls)));
        else if (cls.Derives("CardPoolModel")) _data.Pools.Add(Fill(cls, Pool(cls, "card", "GenerateAllCards", "Card")));
        else if (cls.Derives("RelicPoolModel")) _data.Pools.Add(Fill(cls, Pool(cls, "relic", "GenerateAllRelics", "Relic")));
        else if (cls.Derives("PotionPoolModel")) _data.Pools.Add(Fill(cls, Pool(cls, "potion", "GenerateAllPotions", "Potion")));
        else if (cls.Derives("OrbModel")) _data.Orbs.Add(Fill(cls, new MiscRecord { Kind = "orb" }));
        else if (cls.Derives("EnchantmentModel")) _data.Enchantments.Add(Fill(cls, new MiscRecord { Kind = "enchantment" }));
        else if (cls.Derives("AfflictionModel")) _data.Afflictions.Add(Fill(cls, new MiscRecord { Kind = "affliction" }));
        else if (cls.Derives("ModifierModel")) _data.Modifiers.Add(Fill(cls, new MiscRecord { Kind = "modifier" }));
    }

    /// <summary>Common fields: ids, source pointers, vars, generic props, deprecation flag.</summary>
    private T Fill<T>(ParsedClass cls, T record) where T : ContentRecord
    {
        record.Id = Slug.Of(cls.Name);
        record.ClassName = cls.Name;
        record.SourceType = cls.FullName;
        record.SourceFile = cls.File;
        record.BaseClass = cls.BaseName;
        record.IsDeprecated = cls.Name.Contains("Deprecated", StringComparison.Ordinal);
        var vars = Vars(cls, record);
        if (vars.Count > 0) record.Vars = vars;
        var props = Props(cls);
        if (props.Count > 0) record.Props = props;
        return record;
    }

    private static readonly HashSet<string> TypedProps =
    [
        "CanonicalVars", "CanonicalKeywords", "CanonicalTags", "HasEnergyCostX", "MaxUpgradeLevel", "CanonicalStarCost", "GainsBlock",
        "Rarity", "Usage", "TargetType", "Type", "StackType", "InstanceType", "AllowNegative", "MerchantCost",
        "MinInitialHp", "MaxInitialHp", "RoomType", "IsWeak", "Tags", "AllPossibleMonsters", "MinGoldReward", "MaxGoldReward",
        "CanonicalEncounter", "IsShared", "StartingHp", "StartingGold", "MaxEnergy", "BaseOrbSlotCount", "Gender", "CardPool",
        "RelicPool", "PotionPool", "StartingDeck", "StartingRelics", "StartingPotions", "UnlocksAfterRunAs", "IsPlayable",
        "Index", "IsDefault", "NumberOfWeakEncounters", "BaseNumberOfRooms", "BossDiscoveryOrder", "AllEvents", "AllAncients",
        "Title", "EnergyColorName", "IsColorless", "ExtraHoverTips", "ShouldReceiveCombatHooks", "MultiplayerConstraint",
    ];

    /// <summary>Short overridden properties declared on the class itself that no typed field covers.</summary>
    private static Dictionary<string, string> Props(ParsedClass cls)
    {
        var props = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in cls.Decl.Members.OfType<PropertyDeclarationSyntax>())
        {
            var name = p.Identifier.Text;
            if (TypedProps.Contains(name) || NoisyProp().IsMatch(name)) continue;
            if (!p.Modifiers.Any(SyntaxKind.OverrideKeyword)) continue;
            var expr = Syntax.ValueExpr(p);
            if (expr is null) continue;
            var text = Syntax.Compact(expr, 160);
            if (text.Contains("event:/") || text.Contains("res://") || text.StartsWith("new Color", StringComparison.Ordinal)) continue;
            props[name] = text;
        }
        return props;
    }

    private List<DynamicVarRecord> Vars(ParsedClass cls, ContentRecord record)
    {
        var result = new List<DynamicVarRecord>();
        var prop = cls.Property("CanonicalVars");
        if (prop is null) return result;
        var expr = Syntax.ValueExpr(prop);
        if (expr is null)
        {
            // a computed getter; harvest object creations from the whole property so nothing is silently dropped
            record.Warn("CanonicalVars is a computed getter; vars harvested from its body");
            return HarvestVars(prop, cls);
        }
        return HarvestVars(expr, cls);
    }

    private List<DynamicVarRecord> HarvestVars(SyntaxNode node, ParsedClass cls)
    {
        var result = new List<DynamicVarRecord>();
        foreach (var oc in node.DescendantNodesAndSelf().OfType<ObjectCreationExpressionSyntax>())
        {
            string kind; string? power = null;
            switch (oc.Type)
            {
                case GenericNameSyntax g when g.Identifier.Text.EndsWith("Var", StringComparison.Ordinal):
                    kind = g.Identifier.Text; power = g.TypeArgumentList.Arguments[0].ToString(); break;
                case IdentifierNameSyntax i when i.Identifier.Text.EndsWith("Var", StringComparison.Ordinal):
                    kind = i.Identifier.Text; break;
                default: continue;
            }
            var args = oc.ArgumentList?.Arguments.Select(a => a.Expression).ToList() ?? [];
            var name = args.Count > 0 ? Syntax.Str(args[0]) : null;
            name ??= power ?? (kind == "DynamicVar" ? "?" : kind[..^3]);
            var numeric = args.Select(a => cls.ResolveNumber(a)).FirstOrDefault(n => n is not null);
            result.Add(new DynamicVarRecord
            {
                Kind = kind, Name = name, Power = power, Base = numeric,
                Props = Syntax.EnumMembers(oc, "ValueProp") is { Count: > 0 } props ? string.Join("|", props) : null,
                Raw = Syntax.Compact(oc, 200),
            });
        }
        return result;
    }

    // ---------------------------------------------------------------- per-kind readers

    private CardRecord Card(ParsedClass cls)
    {
        var r = new CardRecord { Kind = "card" };
        var ctor = cls.Chain()
            .SelectMany(c => c.Decl.Members.OfType<ConstructorDeclarationSyntax>())
            .FirstOrDefault(c => c.Initializer?.ThisOrBaseKeyword.IsKind(SyntaxKind.BaseKeyword) == true && c.Initializer.ArgumentList.Arguments.Count >= 4 && Syntax.EnumName(c.Initializer.ArgumentList.Arguments[1].Expression) is not null);
        if (ctor is null) r.Warn("no base(cost, type, rarity, target) constructor found");
        else
        {
            var a = ctor.Initializer!.ArgumentList.Arguments;
            var cost = cls.ResolveNumber(a[0].Expression);
            r.Cost = cost?.Value is { } v ? (int)v : null;
            if (r.Cost is null) r.Warn($"cost not a literal: {Syntax.Compact(a[0].Expression, 80)}");
            r.Type = Syntax.EnumName(a[1].Expression);
            r.Rarity = Syntax.EnumName(a[2].Expression);
            r.Target = Syntax.EnumName(a[3].Expression);
            if (a.Count > 4) r.ShowInLibrary = Syntax.Bool(a[4].Expression, true);
        }
        r.CostIsX = Syntax.Bool(cls.PropertyExpr("HasEnergyCostX"));
        r.Keywords = Syntax.EnumMembers(cls.PropertyExpr("CanonicalKeywords"), "CardKeyword");
        r.Tags = Syntax.EnumMembers(cls.PropertyExpr("CanonicalTags"), "CardTag");
        r.MaxUpgradeLevel = Syntax.Int(cls.PropertyExpr("MaxUpgradeLevel"));
        var star = Syntax.Int(cls.PropertyExpr("CanonicalStarCost"));
        r.StarCost = star is null or < 0 ? null : star;
        r.GainsBlock = Syntax.Bool(cls.PropertyExpr("GainsBlock"));
        r.Upgrades = Upgrades(cls, r);
        return r;
    }

    private List<UpgradeRecord> Upgrades(ParsedClass cls, ContentRecord record)
    {
        var result = new List<UpgradeRecord>();
        var m = cls.Method("OnUpgrade");
        if (m?.Body is null) return result;
        foreach (var st in m.Body.Statements)
        {
            var rec = new UpgradeRecord { Raw = Syntax.Compact(st, 200) };
            if (st is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax call } inv }
                && call.Name.Identifier.Text is "UpgradeValueBy" or "UpgradeBy"
                && inv.ArgumentList.Arguments.Count == 1)
            {
                rec.Target = call.Expression switch
                {
                    MemberAccessExpressionSyntax { Name.Identifier.Text: "EnergyCost" } => "EnergyCost",
                    MemberAccessExpressionSyntax t => _varAccessors.GetValueOrDefault(t.Name.Identifier.Text, t.Name.Identifier.Text),
                    ElementAccessExpressionSyntax e => Syntax.Str(e.ArgumentList.Arguments[0].Expression),
                    _ => null,
                };
                rec.By = cls.ResolveNumber(inv.ArgumentList.Arguments[0].Expression)?.Value;
            }
            else if (st is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "AddKeyword" or "RemoveKeyword" } kw } kinv }
                     && kinv.ArgumentList.Arguments.Count == 1)
            {
                // upgrades that change keywords instead of numbers, e.g. AddKeyword(CardKeyword.Innate)
                rec.Target = "Keywords";
                rec.Change = (kw.Identifier.Text == "AddKeyword" ? "+" : "-") + Syntax.EnumName(kinv.ArgumentList.Arguments[0].Expression);
            }
            result.Add(rec);
        }
        return result;
    }

    private RelicRecord Relic(ParsedClass cls)
    {
        var r = new RelicRecord { Kind = "relic", Rarity = Syntax.EnumName(cls.PropertyExpr("Rarity")) };
        if (r.Rarity is null) r.Warn("rarity not found");
        if (cls.Declares("MerchantCost"))
        {
            var expr = cls.PropertyExpr("MerchantCost");
            r.MerchantCost = expr is null ? null : cls.ResolveNumber(expr) ?? new NumberValue { Raw = Syntax.Compact(expr) };
        }
        else if (r.Rarity is not null && _byName.TryGetValue("RelicModel", out var baseModel) && baseModel.PropertyExpr("MerchantCost") is { } table)
        {
            var arm = table.DescendantNodesAndSelf().OfType<SwitchExpressionArmSyntax>().FirstOrDefault(a => a.Pattern.ToString().EndsWith("." + r.Rarity, StringComparison.Ordinal));
            if (arm is not null) r.MerchantCost = Syntax.Number(arm.Expression);
        }
        return r;
    }

    private static PotionRecord Potion(ParsedClass cls) => new()
    {
        Kind = "potion",
        Rarity = Syntax.EnumName(cls.PropertyExpr("Rarity")),
        Usage = Syntax.EnumName(cls.PropertyExpr("Usage")),
        Target = Syntax.EnumName(cls.PropertyExpr("TargetType")),
    };

    private static PowerRecord Power(ParsedClass cls)
    {
        var r = new PowerRecord
        {
            Kind = "power",
            Type = Syntax.EnumName(cls.PropertyExpr("Type")),
            StackType = Syntax.EnumName(cls.PropertyExpr("StackType")),
            InstanceType = Syntax.EnumName(cls.PropertyExpr("InstanceType")),
            AllowNegative = Syntax.Bool(cls.PropertyExpr("AllowNegative")),
        };
        // temporary strength/dexterity/focus powers compute Buff or Debuff from the sign of their amount
        if (r.Type is null && cls.Property("Type") is { } computed)
            r.Type = "computed: " + Syntax.Compact(computed.AccessorList ?? (SyntaxNode?)computed.ExpressionBody, 160);
        return r;
    }

    private MonsterRecord Monster(ParsedClass cls)
    {
        var r = new MonsterRecord { Kind = "monster" };
        r.MinHp = HpValue(cls, "MinInitialHp", r);
        r.MaxHp = HpValue(cls, "MaxInitialHp", r);
        var machine = cls.Method("GenerateMoveStateMachine");
        if (machine is null) r.Warn("no GenerateMoveStateMachine");
        else
        {
            r.Ai = Ai(cls, machine, r);
            foreach (var oc in machine.DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Where(o => o.Type is IdentifierNameSyntax { Identifier.Text: "MoveState" }))
            {
                var args = oc.ArgumentList?.Arguments.Select(a => a.Expression).ToList() ?? [];
                if (args.Count == 0 || Syntax.Str(args[0]) is not { } stateId) continue;
                var move = new MonsterMoveRecord { StateId = stateId };
                foreach (var intent in args.Skip(2).SelectMany(a => a.DescendantNodesAndSelf().OfType<ObjectCreationExpressionSyntax>()))
                {
                    var typeName = intent.Type switch { IdentifierNameSyntax i => i.Identifier.Text, GenericNameSyntax g => g.Identifier.Text, _ => null };
                    if (typeName is null || !typeName.EndsWith("Intent", StringComparison.Ordinal)) continue;
                    var ia = intent.ArgumentList?.Arguments.Select(a => a.Expression).ToList() ?? [];
                    move.Intents.Add(new IntentRecord
                    {
                        Kind = typeName[..^6],
                        Amount = ia.Count > 0 ? IntentNumber(cls, ia[0]) : null,
                        Repeat = ia.Count > 1 ? IntentNumber(cls, ia[1]) : null,
                        Raw = Syntax.Compact(intent, 160),
                    });
                }
                r.Moves.Add(move);
            }
            if (r.Moves.Count == 0) r.Warn("no MoveState found in GenerateMoveStateMachine");
        }
        return r;
    }

    private static NumberValue? HpValue(ParsedClass cls, string prop, ContentRecord record)
    {
        var expr = cls.PropertyExpr(prop);
        if (expr is null) { record.Warn($"{prop} is not a simple expression"); return null; }
        return cls.ResolveNumber(expr) ?? new NumberValue { Raw = Syntax.Compact(expr, 160) };
    }

    /// <summary>Intent arguments are ints, private properties, or <c>() =&gt; expr</c> lambdas; all three reduce the same way.</summary>
    private static NumberValue? IntentNumber(ParsedClass cls, ExpressionSyntax expr)
    {
        var body = expr is LambdaExpressionSyntax { Body: ExpressionSyntax lambdaBody } ? lambdaBody : expr;
        return cls.ResolveNumber(body) ?? new NumberValue { Raw = Syntax.Compact(body, 120) };
    }

    private EncounterRecord Encounter(ParsedClass cls)
    {
        var r = new EncounterRecord
        {
            Kind = "encounter",
            RoomType = Syntax.EnumName(cls.PropertyExpr("RoomType")),
            IsWeak = Syntax.Bool(cls.PropertyExpr("IsWeak")),
            Tags = Syntax.EnumMembers(cls.PropertyExpr("Tags"), "EncounterTag"),
            Monsters = Syntax.GenericArgsDistinct(cls.Decl, "Monster"),
        };
        if (r.RoomType is null) r.Warn("RoomType not found");
        r.Bucket = r.RoomType switch
        {
            "Monster" => r.IsWeak ? "weak" : "normal",
            "Elite" => "elite",
            "Boss" => "boss",
            _ => "other",
        };
        if (cls.Declares("MinGoldReward")) r.MinGold = cls.ResolveNumber(cls.PropertyExpr("MinGoldReward")!) ?? new NumberValue { Raw = Syntax.Compact(cls.PropertyExpr("MinGoldReward")) };
        if (cls.Declares("MaxGoldReward")) r.MaxGold = cls.ResolveNumber(cls.PropertyExpr("MaxGoldReward")!) ?? new NumberValue { Raw = Syntax.Compact(cls.PropertyExpr("MaxGoldReward")) };
        return r;
    }

    private static EventRecord Event(ParsedClass cls) => new()
    {
        Kind = cls.Derives("AncientEventModel") ? "ancient" : "event",
        IsAncient = cls.Derives("AncientEventModel"),
        Encounter = Syntax.GenericArgs(cls.PropertyExpr("CanonicalEncounter"), "Encounter").FirstOrDefault(),
    };

    private static CharacterRecord Character(ParsedClass cls)
    {
        var r = new CharacterRecord
        {
            Kind = "character",
            StartingHp = Syntax.Int(cls.PropertyExpr("StartingHp")),
            StartingGold = Syntax.Int(cls.PropertyExpr("StartingGold")),
            MaxEnergy = Syntax.Int(cls.PropertyExpr("MaxEnergy")),
            OrbSlots = Syntax.Int(cls.PropertyExpr("BaseOrbSlotCount")),
            Gender = Syntax.EnumName(cls.PropertyExpr("Gender")),
            CardPool = Syntax.GenericArgs(cls.PropertyExpr("CardPool"), "CardPool").FirstOrDefault(),
            RelicPool = Syntax.GenericArgs(cls.PropertyExpr("RelicPool"), "RelicPool").FirstOrDefault(),
            PotionPool = Syntax.GenericArgs(cls.PropertyExpr("PotionPool"), "PotionPool").FirstOrDefault(),
            StartingRelics = Syntax.GenericArgs(cls.PropertyExpr("StartingRelics"), "Relic"),
            StartingPotions = Syntax.GenericArgs(cls.PropertyExpr("StartingPotions"), "Potion"),
            UnlocksAfterRunAs = Syntax.GenericArgs(cls.PropertyExpr("UnlocksAfterRunAs"), "Character").FirstOrDefault(),
            IsPlayable = Syntax.Bool(cls.PropertyExpr("IsPlayable"), true),
        };
        foreach (var card in Syntax.GenericArgs(cls.PropertyExpr("StartingDeck"), "Card"))
            r.StartingDeck[card] = r.StartingDeck.GetValueOrDefault(card) + 1;
        if (r.StartingHp is null) r.Warn("StartingHp not a literal");
        return r;
    }

    private static ActRecord Act(ParsedClass cls)
    {
        var r = new ActRecord
        {
            Kind = "act",
            Index = Syntax.Int(cls.PropertyExpr("Index")),
            IsDefault = Syntax.Bool(cls.PropertyExpr("IsDefault")),
            NumberOfWeakEncounters = Syntax.Int(cls.PropertyExpr("NumberOfWeakEncounters")),
            BaseNumberOfRooms = Syntax.Int(cls.PropertyExpr("BaseNumberOfRooms")),
            BossDiscoveryOrder = Syntax.GenericArgs(cls.PropertyExpr("BossDiscoveryOrder"), "Encounter"),
            Events = Syntax.GenericArgs(cls.PropertyExpr("AllEvents"), "Event"),
            Ancients = Syntax.GenericArgs(cls.PropertyExpr("AllAncients"), "AncientEvent"),
            FirstRunFixedOrder = Syntax.GenericArgs(cls.Method("ApplyActDiscoveryOrderModifications"), "SwapToOrCreateAtIndex", 1),
            MapPointTypes = cls.Method("GetMapPointTypes") is { } mpt ? Syntax.Compact(mpt.Body ?? (SyntaxNode?)mpt.ExpressionBody, 300) : null,
        };
        // all encounters land in NormalEncounters for now; LinkActs re-buckets them once encounter records exist
        r.NormalEncounters = Syntax.GenericArgsDistinct(cls.Method("GenerateAllEncounters"), "Encounter");
        if (r.NormalEncounters.Count == 0) r.Warn("GenerateAllEncounters lists no encounters");
        return r;
    }

    private static PoolRecord Pool(ParsedClass cls, string poolKind, string generator, string modelMethod) => new()
    {
        Kind = "pool",
        PoolKind = poolKind,
        EnergyColorName = Syntax.Str(cls.PropertyExpr("EnergyColorName")),
        IsColorless = Syntax.Bool(cls.PropertyExpr("IsColorless")),
        Members = Syntax.GenericArgsDistinct(cls.Method(generator), modelMethod),
    };

    // ---------------------------------------------------------------- relations

    private void LinkPools()
    {
        // RandomCharacter and the deprecated placeholder reuse real pools, so only real characters may claim one
        var poolOwner = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in _data.Characters.Where(c => c.IsPlayable && !c.IsDeprecated && c.ClassName != "RandomCharacter"))
        {
            if (c.CardPool is not null) poolOwner.TryAdd(c.CardPool, c.ClassName);
            if (c.RelicPool is not null) poolOwner.TryAdd(c.RelicPool, c.ClassName);
            if (c.PotionPool is not null) poolOwner.TryAdd(c.PotionPool, c.ClassName);
        }
        var cards = _data.Cards.ToDictionary(c => c.ClassName, StringComparer.Ordinal);
        var relics = _data.Relics.ToDictionary(c => c.ClassName, StringComparer.Ordinal);
        var potions = _data.Potions.ToDictionary(c => c.ClassName, StringComparer.Ordinal);
        foreach (var pool in _data.Pools)
        {
            pool.Character = poolOwner.GetValueOrDefault(pool.ClassName);
            pool.Title = pool.Title ?? Regex.Replace(pool.ClassName, "(Card|Relic|Potion)Pool$", "");
            var deprecatedPool = pool.IsDeprecated;
            foreach (var member in pool.Members)
            {
                ContentRecord? rec = pool.PoolKind switch
                {
                    "card" => cards.GetValueOrDefault(member),
                    "relic" => relics.GetValueOrDefault(member),
                    "potion" => potions.GetValueOrDefault(member),
                    _ => null,
                };
                if (rec is null) { pool.Warn($"member {member} has no record"); continue; }
                var (pools, characters) = rec switch
                {
                    CardRecord c => (c.Pools, c.Characters),
                    RelicRecord c => (c.Pools, c.Characters),
                    PotionRecord c => (c.Pools, c.Characters),
                    _ => (null, null),
                };
                pools!.Add(pool.ClassName);
                if (pool.Character is not null && !characters!.Contains(pool.Character)) characters.Add(pool.Character);
                if (deprecatedPool) rec.IsDeprecated = true;
            }
        }
        foreach (var c in _data.Characters)
        {
            foreach (var card in c.StartingDeck.Keys)
                if (cards.TryGetValue(card, out var rec) && !rec.StarterFor.Contains(c.ClassName)) rec.StarterFor.Add(c.ClassName);
            foreach (var relic in c.StartingRelics)
                if (relics.TryGetValue(relic, out var rec) && !rec.StarterFor.Contains(c.ClassName)) rec.StarterFor.Add(c.ClassName);
        }
    }

    private void LinkActs()
    {
        var encounters = _data.Encounters.ToDictionary(e => e.ClassName, StringComparer.Ordinal);
        var monsters = _data.Monsters.ToDictionary(m => m.ClassName, StringComparer.Ordinal);
        var events = _data.Events.ToDictionary(e => e.ClassName, StringComparer.Ordinal);

        foreach (var enc in _data.Encounters)
            foreach (var m in enc.Monsters)
                if (monsters.TryGetValue(m, out var mon)) mon.Encounters.Add(enc.ClassName);
                else enc.Warn($"monster {m} has no record");

        foreach (var act in _data.Acts)
        {
            var all = act.NormalEncounters;
            act.NormalEncounters = [];
            foreach (var name in all)
            {
                if (!encounters.TryGetValue(name, out var enc)) { act.Warn($"encounter {name} has no record"); continue; }
                enc.Acts.Add(act.ClassName);
                (enc.Bucket switch
                {
                    "weak" => act.WeakEncounters,
                    "elite" => act.EliteEncounters,
                    "boss" => act.BossEncounters,
                    _ => act.NormalEncounters,
                }).Add(name);
                foreach (var m in enc.Monsters)
                {
                    if (!act.Monsters.Contains(m)) act.Monsters.Add(m);
                    if (monsters.TryGetValue(m, out var mon) && !mon.Acts.Contains(act.ClassName)) mon.Acts.Add(act.ClassName);
                }
            }
            foreach (var ev in act.Events.Concat(act.Ancients))
                if (events.TryGetValue(ev, out var rec)) rec.Acts.Add(act.ClassName);
                else act.Warn($"event {ev} has no record");
        }
    }

    /// <summary>ModelDb lists the shared events, ancients and event-only encounters; mark those so "not in any act" is explained.</summary>
    private void LinkSharedLists()
    {
        if (!_byName.TryGetValue("ModelDb", out var db)) { _data.Warnings.Add("ModelDb not found; shared events not marked"); return; }
        var shared = Syntax.GenericArgs(db.Property("AllSharedEvents"), "Event").Concat(Syntax.GenericArgs(db.Property("AllSharedAncients"), "AncientEvent")).ToHashSet(StringComparer.Ordinal);
        foreach (var ev in _data.Events) ev.IsShared = shared.Contains(ev.ClassName);
        var eventEncounters = Syntax.GenericArgs(db.Property("EventEncounters"), "Encounter").ToHashSet(StringComparer.Ordinal);
        foreach (var enc in _data.Encounters)
            if (enc.Acts.Count == 0 && (eventEncounters.Contains(enc.ClassName) || _data.Events.Any(e => e.Encounter == enc.ClassName))) enc.Bucket = "event";
    }

    // ---------------------------------------------------------------- localization

    private static readonly Dictionary<string, string[]> LocTables = new(StringComparer.Ordinal)
    {
        ["card"] = ["cards"], ["relic"] = ["relics"], ["potion"] = ["potions"], ["power"] = ["powers"], ["monster"] = ["monsters"],
        ["encounter"] = ["encounters"], ["event"] = ["events", "ancients"], ["ancient"] = ["ancients", "events"], ["character"] = ["characters"],
        ["act"] = ["acts"], ["orb"] = ["orbs"], ["enchantment"] = ["enchantments"], ["affliction"] = ["afflictions"], ["modifier"] = ["modifiers"],
        ["pool"] = ["card_library"],
    };

    private void JoinLocalization(LocalizationTables loc)
    {
        if (loc.IsEmpty) { _data.Warnings.Add("localization tables not loaded; titles and descriptions are missing"); return; }
        foreach (var rec in _data.All)
        {
            if (!LocTables.TryGetValue(rec.Kind, out var tables)) continue;
            foreach (var table in tables)
            {
                var flat = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (key, value) in loc.WithPrefix(table, rec.Id + "."))
                    if (!key.Contains('.')) flat[key] = value;
                if (flat.Count == 0 && rec is not EventRecord) continue;
                rec.Title ??= flat.GetValueOrDefault("title") ?? flat.GetValueOrDefault("name");
                rec.Description ??= flat.GetValueOrDefault("description");
                flat.Remove("title"); flat.Remove("name"); flat.Remove("description");
                if (flat.Count > 0) rec.Text = flat;
                if (rec is MonsterRecord mon)
                    foreach (var move in mon.Moves)
                        move.Title = MoveTitle(loc, table, rec.Id, move.StateId);
                if (rec is EventRecord ev) JoinEventPages(loc, table, ev);
                if (rec.Title is not null || rec is EventRecord { Options.Count: > 0 }) break;
            }
            if (rec.Title is null && rec.Kind is not "pool") rec.Warn("no localization title found");
        }
    }

    /// <summary>
    /// Move state ids map to bestiary keys by dropping the _MOVE suffix; numbered variants (SWING_1, THRASH2_MOVE,
    /// SLEEP_MOVE_2) share the un-numbered key, so strip trailing digits step by step until a key matches.
    /// </summary>
    private static string? MoveTitle(LocalizationTables loc, string table, string id, string stateId)
    {
        var candidates = new List<string> { stateId };
        var stem = Regex.Replace(stateId, @"_MOVE(_\d+)?$", "");
        candidates.Add(stem);
        candidates.Add(Regex.Replace(stem, @"_?\d+$", ""));
        candidates.Add(Regex.Replace(stem, @"\d+", ""));
        foreach (var c in candidates.Distinct())
            if (loc.Get(table, $"{id}.moves.{c}.title") is { } t) return t;
        return null;
    }

    private static void JoinEventPages(LocalizationTables loc, string table, EventRecord ev)
    {
        var options = new Dictionary<string, EventOptionRecord>(StringComparer.Ordinal);
        foreach (var (suffix, value) in loc.WithPrefix(table, ev.Id + "."))
        {
            var full = ev.Id + "." + suffix;
            if (OptionKey().Match(full) is { Success: true } om)
            {
                var key = $"{om.Groups[1].Value}.pages.{om.Groups[2].Value}.options.{om.Groups[3].Value}";
                if (!options.TryGetValue(key, out var opt)) options[key] = opt = new EventOptionRecord { Key = key };
                if (om.Groups[4].Value == "title") opt.Title = value; else opt.Description = value;
            }
            else if (PageKey().Match(full) is { Success: true } pm && !pm.Groups[2].Value.Contains(".options.", StringComparison.Ordinal))
                ev.Pages.Add(new EventPageRecord { Key = $"{pm.Groups[1].Value}.pages.{pm.Groups[2].Value}", Description = value });
        }
        ev.Options = options.Values.OrderBy(o => o.Key, StringComparer.Ordinal).ToList();
        ev.Pages.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
    }

    // ---------------------------------------------------------------- rules

    private sealed record TopicSpec(string Topic, string Summary, string[] Types, Dictionary<string, string> Algorithms);

    private static readonly TopicSpec[] Topics =
    [
        new("map", "Map grid size, node counts and the placement restrictions StandardActMap enforces.",
            ["StandardActMap", "MapPointTypeCounts", "UnknownMapPointOdds", "GoldenPathActMap", "SpoilsActMap"],
            new() { ["StandardActMap"] = "GenerateMap, AssignPointTypes and IsValidPointType: the walk that lays paths and assigns node types", ["MapPathPruning"] = "PruneAndRepair: which paths are removed after generation", ["MapPostProcessing"] = "CenterGrid, SpreadAdjacentMapPoints, StraightenPaths: cosmetic passes on the grid" }),
        new("acts", "How an act draws its rooms: weak fights first, then regular, elites and the boss.",
            ["ActModel"],
            new() { ["ActModel"] = "GenerateRooms: grab-bag draws with AddWithoutRepeatingTags so consecutive fights never share an EncounterTag" }),
        new("rewards", "Card rarity odds per room type, potion drop odds and gold ranges.",
            ["CardRarityOdds", "PotionRewardOdds", "GoldReward", "EncounterModel", "CardReward", "RelicReward", "PotionReward", "RewardsSet", "AbstractOdds"],
            new() { ["CardRarityOdds"] = "Roll: rare pity offset grows per non-rare reward and resets on a rare", ["PotionRewardOdds"] = "Roll: potion pity that climbs toward targetOdds", ["RewardsSet"] = "how the reward list for a room is assembled" }),
        new("merchant", "Shop prices for cards, relics, potions and card removal, and the shop inventory shape.",
            ["MerchantCardEntry", "MerchantPotionEntry", "MerchantRelicEntry", "MerchantCardRemovalEntry", "MerchantInventory", "RelicModel"],
            new() { ["MerchantInventory"] = "how the shop stocks colored cards, colorless cards, relics and potions" }),
        new("ascension", "Ascension levels and the helper every ascension-dependent value goes through.",
            ["AscensionHelper", "AscensionLevel"],
            new() { ["AscensionHelper"] = "GetValueIfAscension: values in this compendium carry both branches wherever it is used" }),
        new("restsite", "Rest site options and their constants.",
            ["RestSiteOption", "HealRestSiteOption", "SmithRestSiteOption", "CookRestSiteOption", "DigRestSiteOption", "LiftRestSiteOption", "MendRestSiteOption", "KindleRestSiteOption", "CloneRestSiteOption", "HatchRestSiteOption"],
            new()),
        new("characters", "Defaults every character inherits unless overridden.",
            ["CharacterModel"], new()),
        new("cards", "Defaults every card inherits, card creation options and rarity odds selection.",
            ["CardModel", "CardCreationOptions"], new()),
        new("potions", "Potion defaults and player odds sets.",
            ["PotionModel", "PlayerOddsSet", "RunOddsSet"], new()),
    ];

    private void ExtractRules(LocalizationTables loc)
    {
        foreach (var spec in Topics)
        {
            var topic = new RuleTopic { Topic = spec.Topic, Summary = spec.Summary, AlgorithmTypes = spec.Algorithms };
            foreach (var typeName in spec.Types)
            {
                if (!_byName.TryGetValue(typeName, out var cls))
                {
                    var enumFile = Directory.EnumerateFiles(_sts2Root, typeName + ".cs", SearchOption.AllDirectories).FirstOrDefault();
                    if (enumFile is not null) ReadEnum(enumFile, typeName, topic);
                    else _data.Warnings.Add($"rules/{spec.Topic}: type {typeName} not found");
                    continue;
                }
                topic.Types.Add(cls.FullName);
                foreach (var member in cls.Decl.Members)
                {
                    switch (member)
                    {
                        case FieldDeclarationSyntax f:
                            foreach (var v in f.Declaration.Variables)
                                if (v.Initializer is not null) AddRule(topic, cls, v.Identifier.Text, "field", v.Initializer.Value, f);
                            break;
                        case PropertyDeclarationSyntax p:
                            var pe = Syntax.ValueExpr(p);
                            if (pe is not null) AddRule(topic, cls, p.Identifier.Text, "property", pe, p);
                            else if (p.AccessorList is not null && Syntax.SwitchArms(p.AccessorList) is { Count: > 0 } arms)
                                topic.Members.Add(new RuleMember { Type = cls.Name, Member = p.Identifier.Text, MemberKind = "property", Value = "(getter with switch)", Arms = arms, Doc = Syntax.DocComment(p) });
                            break;
                        case MethodDeclarationSyntax m:
                            var me = Syntax.ValueExpr(m);
                            if (me is not null) AddRule(topic, cls, m.Identifier.Text, "method", me, m);
                            else if (m.Body is not null && Syntax.SwitchArms(m.Body) is { Count: > 0 } marms)
                                topic.Members.Add(new RuleMember { Type = cls.Name, Member = m.Identifier.Text, MemberKind = "method", Value = "(method with switch)", Arms = marms, Doc = Syntax.DocComment(m) });
                            break;
                    }
                }
            }
            if (spec.Topic == "ascension" && loc["ascension"] is { } asc)
                topic.Text = asc.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value);
            _data.Rules.Add(topic);
        }
    }

    [GeneratedRegex(@"\d|\b[A-Z][A-Za-z]+\.[A-Z][A-Za-z]+\b")]
    private static partial Regex LooksLikeRule();

    /// <summary>Values that are text lookups, asset loads or serialization plumbing rather than gameplay numbers.</summary>
    [GeneratedRegex(@"LocString|ImageHelper|Texture|ResourceLoader|\.tscn|\.tres|base\.Id|Serializ|Pronoun|Quote|GetImagePath|Godot\.|Concat\(|Load<")]
    private static partial Regex NoisyRuleValue();

    private void AddRule(RuleTopic topic, ParsedClass cls, string name, string kind, ExpressionSyntax expr, SyntaxNode member)
    {
        var text = Syntax.Compact(expr, 400);
        if (text.Contains("event:/") || text.Contains("res://") || text.StartsWith("new Color", StringComparison.Ordinal)) return;
        if (NoisyProp().IsMatch(name) || NoisyRuleValue().IsMatch(text)) return;
        if (!LooksLikeRule().IsMatch(text)) return;
        if (text.StartsWith('"') && text.EndsWith('"')) return;
        var rule = new RuleMember
        {
            Type = cls.Name, Member = name, MemberKind = kind, Value = text,
            Number = Syntax.Number(expr) ?? (expr is IdentifierNameSyntax ? cls.ResolveNumber(expr) : null),
            Doc = Syntax.DocComment(member),
        };
        var arms = Syntax.SwitchArms(expr);
        if (arms.Count > 0) rule.Arms = arms;
        topic.Members.Add(rule);
    }

    private static void ReadEnum(string file, string typeName, RuleTopic topic)
    {
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetCompilationUnitRoot();
        var e = root.DescendantNodes().OfType<EnumDeclarationSyntax>().FirstOrDefault(x => x.Identifier.Text == typeName);
        if (e is null) return;
        topic.Types.Add((e.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString() ?? "") + "." + typeName);
        var i = 0;
        foreach (var m in e.Members)
        {
            var value = m.EqualsValue is not null ? Syntax.Compact(m.EqualsValue.Value, 40) : i.ToString();
            topic.Members.Add(new RuleMember { Type = typeName, Member = m.Identifier.Text, MemberKind = "enum", Value = value, Doc = Syntax.DocComment(m) });
            i++;
        }
    }

    // ---------------------------------------------------------------- glossary

    private void BuildGlossary(LocalizationTables loc)
    {
        _data.Glossary["keywords"] = Glossary(loc, "card_keywords");
        // hover tips define the concepts the keyword table does not: block, channeling, stun, cook, room types; ui entries are dropped
        _data.Glossary["concepts"] = Glossary(loc, "static_hover_tips")
            .Where(e => !(e.Id.StartsWith("NETWORK_PROBLEM", StringComparison.Ordinal) || e.Id.StartsWith("REPLAY", StringComparison.Ordinal) || e.Id is "SETTINGS" or "COMPENDIUM"))
            .ToList();
        _data.Glossary["intents"] = Glossary(loc, "intents");
        var ascension = Glossary(loc, "ascension");
        var levels = _data.Rules.FirstOrDefault(t => t.Topic == "ascension")?.Members.Where(m => m.Type == "AscensionLevel").ToList() ?? [];
        foreach (var entry in ascension)
        {
            // LEVEL_03 pairs with the enum member whose ordinal is 3
            var num = Regex.Match(entry.Id, @"\d+$");
            if (num.Success && int.TryParse(num.Value, out var n) && n < levels.Count) entry.Id = $"{entry.Id} ({levels[n].Member})";
        }
        _data.Glossary["ascension"] = ascension;
    }

    private static List<GlossaryEntry> Glossary(LocalizationTables loc, string table)
    {
        var entries = new Dictionary<string, GlossaryEntry>(StringComparer.Ordinal);
        foreach (var (key, value) in loc.WithPrefix(table, ""))
        {
            var dot = key.LastIndexOf('.');
            if (dot < 0) continue;
            var id = key[..dot];
            var field = key[(dot + 1)..];
            if (!entries.TryGetValue(id, out var e)) entries[id] = e = new GlossaryEntry { Id = id };
            if (field == "title") e.Title = value;
            else if (field == "description") e.Description = value;
        }
        return entries.Values.OrderBy(e => e.Id, StringComparer.Ordinal).ToList();
    }
}
