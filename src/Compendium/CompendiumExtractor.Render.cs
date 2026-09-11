using System.Text.RegularExpressions;

namespace Sts2DevMcp.Compendium;

/// <summary>
/// Turns description templates into readable text once localization is joined. Values come from the record's own
/// vars; implicit template variables the game injects at runtime get the out-of-combat, single-player defaults the
/// card library shows (InCombat, IsMultiplayer and IsOstyAlive false, OnPlayer true). Cards are rendered twice, base
/// and after one upgrade, by replaying the structured <c>OnUpgrade</c> statements onto the var values.
/// </summary>
public sealed partial class CompendiumExtractor
{
    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])")] private static partial Regex CamelBoundary();

    private void RenderTexts(LocalizationTables loc)
    {
        foreach (var rec in _data.All)
        {
            if (rec is CardRecord card) { RenderCard(card, loc); continue; }
            if (rec.Description is null) continue;
            var result = TextRenderer.Render(rec.Description, name => Lookup(rec, null, name), upgraded: false);
            rec.Rendered = result.Text;
            if (result.Unresolved.Count > 0) rec.Unrendered = result.Unresolved;
        }
    }

    private void RenderCard(CardRecord card, LocalizationTables loc)
    {
        var template = card.Description ?? "";
        var baseResult = TextRenderer.Render(template, name => Lookup(card, null, name), upgraded: false);
        card.Rendered = WithKeywords(baseResult.Text, card.Keywords, loc);
        if (baseResult.Unresolved.Count > 0) card.Unrendered = baseResult.Unresolved;

        // the "+" card: numeric upgrades shift var values, keyword upgrades change the keyword list, energy upgrades the cost
        var upgradable = card.Upgrades.Count > 0 || template.Contains("IfUpgraded", StringComparison.Ordinal);
        if (!upgradable || card.MaxUpgradeLevel == 0) return;
        var overrides = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var keywords = new List<string>(card.Keywords);
        foreach (var up in card.Upgrades)
        {
            if (up.Target == "EnergyCost" && up.By is { } dc) card.CostUpgraded = (int)((card.Cost ?? 0) + dc);
            else if (up.Target == "Keywords" && up.Change is { Length: > 1 } change)
            {
                if (change[0] == '+') keywords.Add(change[1..]);
                else keywords.Remove(change[1..]);
            }
            else if (up.Target is { } target && up.By is { } by && Lookup(card, null, target) is decimal current)
                overrides[target] = overrides.GetValueOrDefault(target, current) + by - (overrides.ContainsKey(target) ? current : 0);
        }
        var upResult = TextRenderer.Render(template, name => Lookup(card, overrides, name), upgraded: true);
        card.RenderedUpgraded = WithKeywords(upResult.Text, keywords, loc);
    }

    /// <summary>
    /// Card text never spells out its keywords; the frame draws them. Empty vanilla descriptions (Wound, Dazed, most
    /// curses) become the keyword names alone, and any keyword the text does not already mention is appended.
    /// </summary>
    private static string WithKeywords(string text, List<string> keywords, LocalizationTables loc)
    {
        var extra = new List<string>();
        foreach (var k in keywords)
        {
            var title = loc.Get("card_keywords", $"{CamelBoundary().Replace(k, "_").ToUpperInvariant()}.title") ?? k;
            if (!text.Contains(title, StringComparison.OrdinalIgnoreCase)) extra.Add(title + ".");
        }
        if (extra.Count == 0) return text;
        return text.Length == 0 ? string.Join(" ", extra) : text + " " + string.Join(" ", extra);
    }

    /// <summary>Resolves a template variable to its static value; null when only the running game knows it.</summary>
    private static object? Lookup(ContentRecord rec, Dictionary<string, decimal>? overrides, string name)
    {
        if (overrides is not null && overrides.TryGetValue(name, out var o)) return o;
        if (rec.Vars?.FirstOrDefault(v => v.Name == name) is { } v && v.Base?.Value is { } value) return value;
        switch (name)
        {
            case "InCombat" or "IsMultiplayer" or "IsOstyAlive": return false;
            case "OnPlayer": return true;
            case "energyPrefix": return "Energy";
            case "singleStarIcon": return "Star";
        }
        if (rec is CardRecord card)
        {
            if (name == "TargetType") return card.Target;
            if (name == "GainsBlock") return card.GainsBlock;
        }
        return null;
    }
}
