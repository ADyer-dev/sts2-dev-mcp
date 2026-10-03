using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Runs;
using Sts2DevBridge.Core;

namespace Sts2DevBridge;

/// <summary>
/// The only code that touches game APIs. Copies primitives into a <see cref="GameSnapshot"/>; it never calls a
/// method that changes state. Runs on the main thread (see <see cref="GodotMainThreadDispatcher"/>).
/// Verified in game only; re-check the member names after a game patch with ref_get_type.
/// </summary>
public sealed class GameStateSource : IGameStateSource
{
    /// <inheritdoc />
    public GameSnapshot Capture()
    {
        // RunManager.State is private; DebugOnlyGetState is its public read-only accessor (decompiled RunManager)
        // singletons can be null while the game boots or swaps scenes; that reads as no run, not an error
        var run = RunManager.Instance?.DebugOnlyGetState();
        var localId = LocalContext.NetId;

        var players = new List<PlayerSnapshot>();
        if (run is not null)
        {
            foreach (var p in run.Players)
            {
                players.Add(new PlayerSnapshot(
                    p.NetId,
                    p.Character?.Id.Entry,
                    p.Gold,
                    p.Deck.Cards.Count,
                    p.PotionSlots.Select(slot => slot?.Id.Entry).ToList(),
                    localId.HasValue && localId.Value == p.NetId));
            }
        }

        var netType = RunManager.Instance?.NetService?.Type ?? NetGameType.None;
        var coop = run is not null && (players.Count > 1 || netType is NetGameType.Host or NetGameType.Client);
        // TotalFloor sums map point history, so it is 0 before the first map node; confirm against the in-game counter
        var runSnap = new RunSnapshot(run is not null, coop, run?.TotalFloor ?? 0);

        var screen = ActiveScreenContext.Instance?.GetCurrentScreen()?.GetType().Name;
        return new GameSnapshot(screen, runSnap, players, NodeContributionReader.Read());
    }
}
