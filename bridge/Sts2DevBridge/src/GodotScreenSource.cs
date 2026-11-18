using Godot;
using Sts2DevBridge.Core;

namespace Sts2DevBridge;

/// <summary>
/// Reads the root viewport the way NFeedbackScreenOpener does (<c>GetViewport().GetTexture().GetImage()</c>) plus the
/// window's stretch transform and, on request, a Control's global rect. <see cref="Grab"/> runs on the main thread and
/// only takes the image handle; format conversion and the byte copy happen in <see cref="ScreenGrab.ReadPixels"/> on a
/// worker thread (a detached Image is plain cpu data). Read-only, except that with <c>restoreMinimized</c> (mirror
/// only, see <see cref="KeepDrawing"/>) a minimized window is restored without activation so the next grab has a
/// fresh frame. Verified in game only.
/// </summary>
/// <param name="restoreMinimized">Restore a minimized window (no focus) before answering viewport_empty.</param>
public sealed class GodotScreenSource(bool restoreMinimized) : IScreenSource
{
    // stands in for "no geometry": the resolver rejects reference and node regions with it
    private static readonly CanvasTransform Unusable = new(0, 0, 0, 0);

    // win32 ShowWindow: shows the window in its last size and position without activating it
    private const int SwShowNoActivate = 4;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hwnd, int cmdShow);

    /// <inheritdoc />
    public ScreenGrab Grab(string? node)
    {
        if (Engine.GetMainLoop() is not SceneTree { Root: { } root }) return Empty();
        // a minimized window keeps a stale or zero-size texture; report it instead of returning an old frame
        if (root.Mode == Window.ModeEnum.Minimized)
        {
            if (restoreMinimized) RestoreWithoutFocus();
            return Empty();
        }
        var image = root.GetTexture()?.GetImage();
        if (image is null || image.IsEmpty()) return Empty();

        // canvas_items stretch: pixel = canvas * scale + letterbox offset; viewport stretch reports identity
        var t = root.GetStretchTransform();
        var transform = t.X.Y == 0 && t.Y.X == 0 ? new CanvasTransform(t.X.X, t.Y.Y, t.Origin.X, t.Origin.Y) : Unusable;

        CanvasRect? rect = null;
        string? nodeError = null;
        if (node is not null) (rect, nodeError) = ResolveNode(root, node);
        return new ScreenGrab(image.GetWidth(), image.GetHeight(), transform, rect, nodeError, () => ReadPixels(image));
    }

    private static ScreenGrab Empty() => new(0, 0, Unusable, null, null, () => throw new InvalidOperationException("empty viewport"));

    /// <summary>
    /// Shows the minimized root window at its last (possibly parked, off-screen) position without taking focus;
    /// Godot draws it again from the next frame, so the caller's retry gets pixels. Windows only; failures are logged.
    /// </summary>
    private static void RestoreWithoutFocus()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var hwnd = (nint)DisplayServer.WindowGetNativeHandle(DisplayServer.HandleType.WindowHandle);
            if (hwnd == 0) return;
            ShowWindow(hwnd, SwShowNoActivate);
            BridgeEntry.Logger.Info($"{BridgeEntry.ModId}: {KeepDrawing.RestoredMessage}");
        }
        catch (Exception ex)
        {
            BridgeEntry.Logger.Error($"{BridgeEntry.ModId} keep-drawing: restore failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Absolute <c>/root/...</c> paths resolve directly; a bare name is the first match of FindChild (selectors cannot
    /// contain its * and ? wildcards). The rect includes canvas layer transforms, before the window stretch.
    /// </summary>
    private static (CanvasRect?, string?) ResolveNode(Window root, string selector)
    {
        var found = selector.StartsWith('/') ? root.GetNodeOrNull(selector) : root.FindChild(selector, true, false);
        if (found is null || !GodotObject.IsInstanceValid(found)) return (null, $"no node matches '{selector}' on the current screen");
        if (found is not Control control) return (null, $"node '{selector}' is a {found.GetClass()}, not a Control");
        if (!control.IsVisibleInTree()) return (null, $"node '{selector}' is hidden");
        var r = control.GetGlobalTransformWithCanvas() * new Rect2(Vector2.Zero, control.Size);
        return (new CanvasRect(r.Position.X, r.Position.Y, r.Size.X, r.Size.Y), null);
    }

    /// <summary>Converts to rgb8/rgba8 when needed and copies the bytes; runs on a worker thread.</summary>
    private static RawFrame ReadPixels(Image image)
    {
        try
        {
            if (image.HasMipmaps()) image.ClearMipmaps();
            var format = image.GetFormat();
            if (format is not (Image.Format.Rgb8 or Image.Format.Rgba8)) image.Convert(Image.Format.Rgba8);
            var channels = image.GetFormat() == Image.Format.Rgb8 ? 3 : 4;
            return new RawFrame(image.GetWidth(), image.GetHeight(), channels, image.GetData());
        }
        finally
        {
            image.Dispose();
        }
    }
}

/// <summary>Wires the screenshot route into the bridge; kept here so the entry point changes by one line.</summary>
public static class ScreenshotRoute
{
    /// <summary>
    /// Maps <see cref="ScreenshotProtocol.Path"/> on <paramref name="handler"/> with a main-thread grab.
    /// <c>restoreMinimized</c> comes from <see cref="KeepDrawing.IsEnabled"/> and is true only in the gated mirror.
    /// </summary>
    public static void Register(BridgeRequestHandler handler, string instance, int pid, IMainThreadDispatcher dispatcher, TimeSpan timeout, bool restoreMinimized)
    {
        var source = new GodotScreenSource(restoreMinimized);
        var shots = new ScreenshotHandler(instance, pid, (node, ct) => dispatcher.InvokeAsync(() => source.Grab(node), ct), timeout,
            ex => BridgeEntry.Logger.Error($"screenshot failed: {ex}"));
        handler.Map(ScreenshotProtocol.Path, shots.HandleAsync);
    }
}
