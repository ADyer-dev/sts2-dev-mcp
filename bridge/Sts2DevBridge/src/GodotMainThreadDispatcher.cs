using Godot;
using Sts2DevBridge.Core;

namespace Sts2DevBridge;

/// <summary>
/// Marshals work from the listener's thread pool thread onto the godot main thread through
/// <c>Callable.CallDeferred</c>, which goes through godot's thread-safe message queue. Game objects are not
/// thread-safe, so every snapshot read happens there. Verified in game only.
/// </summary>
public sealed class GodotMainThreadDispatcher : IMainThreadDispatcher
{
    /// <inheritdoc />
    public Task<T> InvokeAsync<T>(Func<T> work, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (ct.IsCancellationRequested)
        {
            tcs.SetCanceled(ct);
            return tcs.Task;
        }
        var registration = ct.Register(() => tcs.TrySetCanceled(ct));
        tcs.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);

        Callable.From(() =>
        {
            // the request already timed out: skip the read instead of doing work nobody waits for
            if (tcs.Task.IsCompleted) return;
            try { tcs.TrySetResult(work()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }).CallDeferred();
        return tcs.Task;
    }
}
