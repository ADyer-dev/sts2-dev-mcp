using Godot;
using Sts2DevBridge.Core;

namespace Sts2DevBridge;

/// <summary>
/// Reads values other mods publish for verification, with no compile-time dependency on them. A mod opts in by
/// adding a node to the <c>sts2_verify</c> group and setting metadata:
/// <c>verify_collection</c> (string, e.g. player_panels) or <c>verify_player</c> (int index),
/// optional <c>verify_order</c> (int), and <c>verify_props</c> (Dictionary of primitives; dotted keys nest).
/// CanvasItem nodes in a collection get <c>visible</c> = IsVisibleInTree() unless they set it. Verified in game only.
/// </summary>
public static class NodeContributionReader
{
    /// <summary>Godot group name mods join.</summary>
    public const string Group = "sts2_verify";

    /// <summary>Collects contributions from every valid node in the group, in tree order.</summary>
    public static IReadOnlyList<NodeContribution> Read()
    {
        if (Engine.GetMainLoop() is not SceneTree tree) return [];
        var list = new List<NodeContribution>();
        foreach (var node in tree.GetNodesInGroup(Group))
        {
            if (list.Count >= StateSerializer.MaxContributions) break;
            try
            {
                if (!GodotObject.IsInstanceValid(node) || !node.IsInsideTree()) continue;
                var collection = Meta(node, "verify_collection") is { VariantType: Variant.Type.String or Variant.Type.StringName } c ? c.AsString() : null;
                int? player = Meta(node, "verify_player") is { VariantType: Variant.Type.Int } p ? p.AsInt32() : null;
                var order = Meta(node, "verify_order") is { VariantType: Variant.Type.Int } o ? o.AsInt32() : list.Count;

                var props = new Dictionary<string, object?>();
                if (Meta(node, "verify_props") is { VariantType: Variant.Type.Dictionary } d)
                    foreach (var (key, value) in d.AsGodotDictionary()) props[key.AsString()] = ToPrimitive(value);
                if (collection is not null && node is CanvasItem item && !props.ContainsKey("visible")) props["visible"] = item.IsVisibleInTree();

                list.Add(new NodeContribution(collection, player, order, props));
            }
            catch (Exception ex)
            {
                // one misbehaving mod node must not fail the whole snapshot
                BridgeEntry.Logger.Warn($"skipped {Group} node: {ex.Message}");
            }
        }
        return list;
    }

    private static Variant? Meta(Node node, string name) => node.HasMeta(name) ? (Variant?)node.GetMeta(name) : null;

    /// <summary>
    /// Variant to a json-safe primitive. Colors become #rrggbb (alpha dropped) to match the harness's hex strings;
    /// other types are returned boxed so the serializer drops them with a warning.
    /// </summary>
    private static object? ToPrimitive(Variant v) => v.VariantType switch
    {
        Variant.Type.Nil => (object?)null,
        Variant.Type.Bool => v.AsBool(),
        Variant.Type.Int => v.AsInt64(),
        Variant.Type.Float => v.AsDouble(),
        Variant.Type.String or Variant.Type.StringName or Variant.Type.NodePath => v.AsString(),
        Variant.Type.Color => "#" + v.AsColor().ToHtml(false).ToLowerInvariant(),
        _ => (object)v,
    };
}
