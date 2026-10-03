using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Sts2DevMcp.Services.GameBridge;

namespace Sts2DevMcp.Tools;

/// <summary>
/// Read-only viewport capture of a running Slay the Spire 2 copy through the Sts2DevBridge mod. Returns the png as
/// mcp image content plus json metadata; optionally saves it under the fixed screenshot folder.
/// </summary>
[McpServerToolType]
public static class GameScreenshotTools
{
    // one pooled loopback client for the server's lifetime (same settings as game_state)
    private static readonly HttpClient Http = GameStateService.CreateHttpClient();

    private static readonly JsonSerializerOptions MetaJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [McpServerTool(Name = "game_screenshot", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "Capture the viewport of a running Slay the Spire 2 copy that has the Sts2DevBridge mod, optionally cropped to a region " +
        "({x,y,w,h} in 1920x1080 reference units by default, the verify harness format; space=pixels for raw viewport pixels) or to a " +
        "ui node's rect (node: a node name or an absolute /root/... path; not together with region). Returns a png image plus json " +
        "metadata {instance,pid,capturedUtc,viewportWidth,viewportHeight,region,width,height,bytes,sha256,path}. saveAs writes " +
        "<saveAs>.png into the screenshot folder (%LOCALAPPDATA%\\sts2-dev-mcp\\screenshots or STS2_DEV_SCREENSHOT_DIR) and returns its path. " +
        "Read-only. Errors start with a stable code: bridge_unavailable, bridge_ambiguous, bridge_timeout, bridge_busy, bridge_capture_failed, " +
        "bridge_viewport_empty (minimized; retry), bridge_node_not_found, bridge_too_large, bridge_unauthorized, bridge_invalid_response " +
        "(also a bridge without this route: rebuild it), screenshot_save_failed, invalid_argument.")]
    public static async Task<CallToolResult> GameScreenshot(
        [Description("auto (the only running copy), host, client1, client2, client3, solo, or a game pid")] string instance = "auto",
        [Description("Optional crop {x,y,w,h}; omit for the whole viewport")] ScreenshotRegion? region = null,
        [Description("reference (default): region in 1920x1080 canvas units scaled to the window; pixels: raw viewport pixels")] string space = "reference",
        [Description("Optional ui node name or absolute /root/... path whose rect becomes the crop; exclusive with region")] string? node = null,
        [Description("Optional file name (1-64 lowercase letters, digits, dashes; no extension) to save the png in the screenshot folder")] string? saveAs = null,
        [Description("Include the png as image content (default true); false returns metadata only, useful with saveAs")] bool includeImage = true,
        [Description("Whole-request timeout in milliseconds, 100-10000; half of it is the bridge's main-thread wait")] int timeoutMs = 4000,
        CancellationToken ct = default)
    {
        GameScreenshotResult result;
        try
        {
            var service = new GameScreenshotService(BridgeInstanceLocator.Default(), Http, ScreenshotStore.Default());
            result = await service.CaptureAsync(new GameScreenshotOptions(instance, region, space, node, saveAs, timeoutMs), ct);
        }
        catch (GameBridgeException ex)
        {
            // mcp exceptions are the only ones whose message reaches the client
            throw new McpException(ex.ToMcpMessage());
        }

        var content = new List<ContentBlock> { new TextContentBlock { Text = JsonSerializer.Serialize(result, MetaJson) } };
        if (includeImage) content.Add(ImageContentBlock.FromBytes(result.Png, "image/png"));
        return new CallToolResult { Content = content };
    }
}
