using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Debug;
using Sts2DevBridge.Core;
using GameDevConsole = MegaCrit.Sts2.Core.DevConsole.DevConsole;

namespace Sts2DevBridge;

/// <summary>
/// Game side of <see cref="ConsoleRoute"/>: hands one already-validated line to the game's own dev console, exactly as
/// typing it would (DevConsole.ProcessCommand: networked commands are queued to all peers in co-op, the line is
/// added to the console history). Every method must run on the main thread. Verified in game only; re-check the
/// member names after a game patch with ref_get_type (NDevConsole._devConsole, DevConsole.ProcessCommand, ModelDb.AllPotions/AllEncounters/AllPowers/AllCards).
/// </summary>
public sealed class DevConsoleRunner
{
    // NDevConsole keeps its DevConsole in a private field; it is the instance whose command table includes debug commands
    private static readonly FieldInfo? ConsoleField = typeof(NDevConsole).GetField("_devConsole", BindingFlags.Instance | BindingFlags.NonPublic);

    private IReadOnlySet<string>? _potionIds, _encounterIds, _powerIds, _cardIds;

    /// <summary>Runs one line. Game exceptions propagate to the dispatcher, which turns them into a 500.</summary>
    public ConsoleOutcome Run(string line)
    {
        if (ConsoleField is null) return new ConsoleOutcome(false, "this game build has no NDevConsole._devConsole; the bridge needs an update");
        NDevConsole node;
        // Instance throws until the console node exists (early boot)
        try { node = NDevConsole.Instance; }
        catch (InvalidOperationException) { return new ConsoleOutcome(false, "the dev console is not created yet; wait for the main menu"); }
        if (ConsoleField.GetValue(node) is not GameDevConsole console)
            return new ConsoleOutcome(false, "the dev console is not ready yet; wait for the main menu");

        // card, power and block throw outside combat (on every peer in co-op) while the caller still sees success
        var name = line.Split(' ', 2)[0];
        if (ConsoleCommandPolicy.NeedsCombat(name) && !CombatManager.Instance.IsInProgress)
            return new ConsoleOutcome(false, ConsoleCommandPolicy.NeedsCombatMessage(name));

        var result = console.ProcessCommand(line);
        return new ConsoleOutcome(result.success, result.msg ?? "");
    }

    /// <summary>Ids for one catalog kind; dispatches to the cached per-kind readers below.</summary>
    public IReadOnlySet<string>? Ids(IdKind kind) => kind switch
    {
        IdKind.Potion => PotionIds(),
        IdKind.Encounter => EncounterIds(),
        IdKind.Power => PowerIds(),
        IdKind.Card => CardIds(),
        _ => null,
    };

    /// <summary>Potion ids from the game's model database, cached after the first successful read; null while it is not loaded.</summary>
    public IReadOnlySet<string>? PotionIds() => Cached(ref _potionIds, () => ModelDb.AllPotions.Select(p => p.Id.Entry));

    /// <summary>Encounter ids (the fight command's catalog), cached like <see cref="PotionIds"/>.</summary>
    public IReadOnlySet<string>? EncounterIds() => Cached(ref _encounterIds, () => ModelDb.AllEncounters.Select(e => e.Id.Entry));

    /// <summary>
    /// Power ids, cached like <see cref="PotionIds"/>. ModelDb.AllPowers is the same set ApplyPowerConsoleCmd builds
    /// (every PowerModel subtype of AllAbstractModelSubtypes through Get/DebugPower).
    /// </summary>
    public IReadOnlySet<string>? PowerIds() => Cached(ref _powerIds, () => ModelDb.AllPowers.Select(p => p.Id.Entry));

    /// <summary>Card ids (the card command's catalog), cached like <see cref="PotionIds"/>.</summary>
    public IReadOnlySet<string>? CardIds() => Cached(ref _cardIds, () => ModelDb.AllCards.Select(c => c.Id.Entry));

    private static IReadOnlySet<string>? Cached(ref IReadOnlySet<string>? cache, Func<IEnumerable<string>> read)
    {
        if (cache is not null) return cache;
        try
        {
            var ids = read().ToHashSet(StringComparer.Ordinal);
            // an empty set means the db is not populated yet; do not cache it or every id would be "unknown"
            if (ids.Count > 0) cache = ids;
            return cache;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
