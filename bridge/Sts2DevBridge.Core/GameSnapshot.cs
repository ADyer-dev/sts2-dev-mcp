namespace Sts2DevBridge.Core;

/// <summary>
/// Plain copy of the game state taken on the main thread. The game-side adapter fills it; everything after this
/// point (serialization, http) is game-independent and unit-tested.
/// </summary>
/// <param name="ScreenTypeName">Class name of the active screen context (e.g. NMapScreen), or null.</param>
/// <param name="Run">Run summary.</param>
/// <param name="Players">Players in run order; empty outside a run.</param>
/// <param name="Contributions">Values mods published on nodes in the <c>sts2_verify</c> group.</param>
public sealed record GameSnapshot(string? ScreenTypeName, RunSnapshot Run, IReadOnlyList<PlayerSnapshot> Players, IReadOnlyList<NodeContribution> Contributions);

/// <summary>Run summary.</summary>
/// <param name="Active">A run is in progress.</param>
/// <param name="Coop">The run has more than one player or a multiplayer net service.</param>
/// <param name="Floor">Total floor count so far.</param>
public sealed record RunSnapshot(bool Active, bool Coop, int Floor);

/// <summary>One player's vanilla state.</summary>
/// <param name="NetId">Network player id (1 for the fastmp host, 1000/2000/3000 for clients, a Steam id otherwise).</param>
/// <param name="Character">Character model entry (e.g. IRONCLAD).</param>
/// <param name="Gold">Current gold.</param>
/// <param name="DeckSize">Cards in the master deck.</param>
/// <param name="PotionSlots">One entry per slot: potion model entry or null when empty.</param>
/// <param name="Local">This game copy controls the player.</param>
public sealed record PlayerSnapshot(ulong NetId, string? Character, int Gold, int DeckSize, IReadOnlyList<string?> PotionSlots, bool Local);

/// <summary>
/// Values a mod published on one node. <paramref name="Player"/> set merges into <c>players[i]</c>; otherwise
/// <paramref name="Collection"/> appends one object to <c>ui.&lt;collection&gt;</c>. Keys may be dotted
/// (<c>cursor.tint</c>, <c>potion_slots.0.id</c>) to build nested objects and arrays.
/// </summary>
/// <param name="Collection">ui collection name, e.g. player_panels.</param>
/// <param name="Player">Player index to merge into.</param>
/// <param name="Order">Sort key inside a collection.</param>
/// <param name="Props">Primitive values only: string, bool, integer, finite double or null.</param>
public sealed record NodeContribution(string? Collection, int? Player, int Order, IReadOnlyDictionary<string, object?> Props);

/// <summary>Reads the live game into a <see cref="GameSnapshot"/>. Must only be called on the game's main thread.</summary>
public interface IGameStateSource
{
    /// <summary>Copies the current state; never mutates the game.</summary>
    GameSnapshot Capture();
}

/// <summary>Runs work on the game's main thread and completes with its result.</summary>
public interface IMainThreadDispatcher
{
    /// <summary>Queues <paramref name="work"/> for the main thread.</summary>
    Task<T> InvokeAsync<T>(Func<T> work, CancellationToken ct);
}
