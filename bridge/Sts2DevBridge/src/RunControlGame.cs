using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Runs;
using Sts2DevBridge.Core;

namespace Sts2DevBridge;

/// <summary>
/// Game half of run control: reads the character select lobby and the run, and applies actions with public game
/// APIs only (no reflection, no harmony). Every member runs on the main thread through
/// <see cref="GodotMainThreadDispatcher"/>; preconditions live in <see cref="RunControlRules"/>.
/// Verified in game only; re-check member names after a game patch with ref_get_type.
/// </summary>
public sealed class RunControlGame : IRunControlGame
{
    // the button container is a handful of levels deep; the cap keeps a broken scene from walking the whole tree
    private const int MaxNodesVisited = 2000;

    /// <inheritdoc />
    public RunControlView Read()
    {
        var current = ActiveScreenContext.Instance?.GetCurrentScreen();
        var screen = current as NCharacterSelectScreen;
        var lobby = screen?.Lobby;
        var run = RunManager.Instance;
        var inRun = run?.IsInProgress ?? false;

        var role = lobby is not null ? Role(lobby.NetService.Type) : inRun ? Role(run!.NetService?.Type ?? NetGameType.None) : NetRole.None;
        var characters = ModelDb.AllCharacters.Select(c => c.Id.Entry).ToList();
        var locked = screen is null ? [] : Buttons(screen).Where(b => b.IsLocked).Select(b => b.Character.Id.Entry).ToList();

        var players = new List<LobbyPlayerView>();
        if (lobby is not null)
            foreach (var p in lobby.Players)
                players.Add(new LobbyPlayerView(p.id, p.character?.Id.Entry, p.isReady, p.id == lobby.NetService.NetId));

        return new RunControlView(current?.GetType().Name, lobby is not null, role, inRun, run?.IsAbandoned ?? false, characters, locked, players);
    }

    /// <inheritdoc />
    public void SelectCharacter(string id)
    {
        // the button path runs NCharacterSelectScreen.SelectCharacter, which updates the ui and calls lobby.SetLocalCharacter
        var button = Buttons(Screen()).FirstOrDefault(b => b.Character.Id.Entry == id)
            ?? throw new InvalidOperationException($"no character select button for {id}");
        button.Select();
    }

    /// <inheritdoc />
    public void SetSeed(string seed) => Lobby().SetSeed(seed);

    /// <inheritdoc />
    public void SetReady() => Lobby().SetReady(ready: true);

    /// <inheritdoc />
    public bool RunStarting() => Lobby().IsAboutToBeginGame();

    /// <inheritdoc />
    public void Abandon() => RunManager.Instance.Abandon();

    /// <inheritdoc />
    /// <remarks>NGame.Quit is what the main menu quit button calls after its confirm popup: it saves window settings,
    /// settings, prefs, progress and profile, then ends the main loop. Network connections drop with the process.</remarks>
    public void Quit() => (NGame.Instance ?? throw new InvalidOperationException("NGame is not ready")).Quit();

    private static NCharacterSelectScreen Screen() =>
        ActiveScreenContext.Instance?.GetCurrentScreen() as NCharacterSelectScreen
        ?? throw new InvalidOperationException("character select screen closed between check and action");

    private static StartRunLobby Lobby() => Screen().Lobby ?? throw new InvalidOperationException("character select has no lobby");

    private static NetRole Role(NetGameType type) => type switch
    {
        NetGameType.Singleplayer => NetRole.Solo,
        NetGameType.Host => NetRole.Host,
        NetGameType.Client => NetRole.Client,
        _ => NetRole.None,
    };

    /// <summary>Non-random character buttons under the screen, breadth first, bounded.</summary>
    private static List<NCharacterSelectButton> Buttons(Node root)
    {
        var found = new List<NCharacterSelectButton>();
        var queue = new Queue<Node>([root]);
        var visited = 0;
        while (queue.Count > 0 && visited++ < MaxNodesVisited)
        {
            var node = queue.Dequeue();
            if (node is NCharacterSelectButton { IsRandom: false } b && b.Character is not null) found.Add(b);
            foreach (var child in node.GetChildren()) queue.Enqueue(child);
        }
        return found;
    }
}
