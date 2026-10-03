using System.Text.RegularExpressions;

namespace Sts2DevMcp.Services.GameBridge;

/// <summary>
/// The only place <c>game_screenshot</c> writes: one folder fixed by the user's environment, never by a tool argument.
/// Callers pick a plain file name (<c>saveAs</c>), so a prompt-injected argument cannot write anywhere else.
/// Default <c>%LOCALAPPDATA%\sts2-dev-mcp\screenshots</c>; <see cref="DirEnvVar"/> overrides it (the harness can point
/// it at a temp folder per run).
/// </summary>
/// <param name="directory">Target folder; created on first save.</param>
public sealed partial class ScreenshotStore(string directory)
{
    /// <summary>Overrides the screenshot folder.</summary>
    public const string DirEnvVar = "STS2_DEV_SCREENSHOT_DIR";

    /// <summary>Absolute target folder.</summary>
    public string Directory { get; } = Path.GetFullPath(directory);

    /// <summary>Store over the env override or the LOCALAPPDATA default.</summary>
    public static ScreenshotStore Default()
    {
        var overrideDir = Environment.GetEnvironmentVariable(DirEnvVar);
        if (!string.IsNullOrWhiteSpace(overrideDir)) return new ScreenshotStore(overrideDir);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new ScreenshotStore(Path.Combine(local, "sts2-dev-mcp", "screenshots"));
    }

    /// <summary>Lowercase letters, digits and inner dashes, 1-64 chars (the harness's screenshot name rule), and no windows device name.</summary>
    public static bool IsValidName(string? name) =>
        name is not null && NamePattern().IsMatch(name) && !DeviceName().IsMatch(name);

    /// <summary>Writes <c>&lt;name&gt;.png</c> atomically (temp file + replace) and returns its full path.</summary>
    /// <exception cref="GameBridgeException">invalid_argument for a bad name, screenshot_save_failed on io errors.</exception>
    public string Save(string name, byte[] png)
    {
        if (!IsValidName(name))
            throw new GameBridgeException(GameBridgeErrors.InvalidArgument, "saveAs must be 1-64 lowercase letters, digits or dashes (no extension, no path)");
        var target = Path.GetFullPath(Path.Combine(Directory, name + ".png"));
        // belt and braces: the name rule already forbids separators
        if (!string.Equals(Path.GetDirectoryName(target), Directory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new GameBridgeException(GameBridgeErrors.InvalidArgument, "saveAs resolved outside the screenshot folder");

        var temp = Path.Combine(Directory, $".{name}.{Guid.NewGuid():N}.tmp");
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllBytes(temp, png);
            // move replaces a pre-planted link itself rather than writing through it
            File.Move(temp, target, overwrite: true);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); } catch (Exception) { /* best effort */ }
            throw new GameBridgeException(GameScreenshotErrors.SaveFailed, $"could not write {target}: {ex.GetType().Name}; check that {DirEnvVar} or the default folder is writable");
        }
    }

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,63})$")]
    private static partial Regex NamePattern();

    [GeneratedRegex("^(con|prn|aux|nul|com[0-9]|lpt[0-9])$")]
    private static partial Regex DeviceName();
}
