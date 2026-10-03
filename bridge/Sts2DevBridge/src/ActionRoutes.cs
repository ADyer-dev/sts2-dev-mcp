using Sts2DevBridge.Core;

namespace Sts2DevBridge;

/// <summary>
/// Builds the state-mutating POST routes. Each route receives the same <see cref="ActionGateDecision"/> and refuses
/// every request while it is closed; when the gate is closed the routes still exist so callers get a clear
/// actions_disabled answer instead of a 404. Add new action routes here.
/// </summary>
public static class ActionRoutes
{
    /// <summary>All action routes for this game process.</summary>
    /// <param name="gate">Decision from <see cref="ActionGate.FromEnvironment"/>.</param>
    /// <param name="instance">Instance name echoed in responses.</param>
    /// <param name="pid">Process id echoed in responses.</param>
    /// <param name="dispatcher">Main-thread dispatcher shared with the read route.</param>
    /// <param name="onError">Logger for unexpected failures.</param>
    public static IReadOnlyList<IBridgeActionRoute> Create(ActionGateDecision gate, string instance, int pid, IMainThreadDispatcher dispatcher, Action<Exception> onError)
    {
        var console = new DevConsoleRunner();
        return
        [
            new ConsoleRoute(gate, instance, pid,
                (line, ct) => dispatcher.InvokeAsync(() => console.Run(line), ct),
                (kind, ct) => dispatcher.InvokeAsync(() => console.Ids(kind), ct),
                onError),
            new RunActionRoute(gate, instance, pid, new RunControlGame(), dispatcher, onError),
        ];
    }
}
