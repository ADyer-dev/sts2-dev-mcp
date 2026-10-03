using Sts2DevMcp.Services.GameBridge;

namespace Sts2DevMcp.Tests.GameBridge;

/// <summary>saveAs writes: one fixed folder, plain names only, atomic replace.</summary>
public sealed class ScreenshotStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sts2-shot-store-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Theory]
    [InlineData("player-gold", true)]
    [InlineData("a", true)]
    [InlineData("cursor-colors-host-2", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("-lead", false)]
    [InlineData("Upper", false)]
    [InlineData("a.png", false)]
    [InlineData("../x", false)]
    [InlineData("..", false)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    [InlineData("C:x", false)]
    [InlineData("con ", false)]
    public void IsValidName_allows_plain_lowercase_names_only(string? name, bool ok)
    {
        Assert.Equal(ok, ScreenshotStore.IsValidName(name));
    }

    [Fact]
    public void IsValidName_caps_length()
    {
        Assert.True(ScreenshotStore.IsValidName(new string('a', 64)));
        Assert.False(ScreenshotStore.IsValidName(new string('a', 65)));
    }

    [Theory]
    [InlineData("con")]
    [InlineData("nul")]
    [InlineData("com1")]
    [InlineData("lpt9")]
    public void IsValidName_rejects_windows_device_names(string name)
    {
        Assert.False(ScreenshotStore.IsValidName(name));
    }

    [Fact]
    public void Save_writes_name_png_inside_the_folder_and_replaces_it()
    {
        var store = new ScreenshotStore(_dir);
        var path = store.Save("shot", [1, 2, 3]);
        Assert.Equal(Path.Combine(Path.GetFullPath(_dir), "shot.png"), path);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(path));

        store.Save("shot", [4]);
        Assert.Equal([4], File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Save_rejects_bad_names_with_invalid_argument()
    {
        var ex = Assert.Throws<GameBridgeException>(() => new ScreenshotStore(_dir).Save("../escape", [1]));
        Assert.Equal(GameBridgeErrors.InvalidArgument, ex.Code);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_dir)!, "escape.png")));
    }

    [Fact]
    public void Save_failure_is_screenshot_save_failed()
    {
        // a file where the folder should be makes the write fail
        File.WriteAllText(_dir + ".blocker", "x");
        try
        {
            var ex = Assert.Throws<GameBridgeException>(() => new ScreenshotStore(_dir + ".blocker").Save("shot", [1]));
            Assert.Equal(GameScreenshotErrors.SaveFailed, ex.Code);
        }
        finally { File.Delete(_dir + ".blocker"); }
    }

    [Fact]
    public void Default_folder_honors_the_env_override()
    {
        var old = Environment.GetEnvironmentVariable(ScreenshotStore.DirEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(ScreenshotStore.DirEnvVar, _dir);
            Assert.Equal(Path.GetFullPath(_dir), ScreenshotStore.Default().Directory);
            Environment.SetEnvironmentVariable(ScreenshotStore.DirEnvVar, null);
            Assert.EndsWith(Path.Combine("sts2-dev-mcp", "screenshots"), ScreenshotStore.Default().Directory);
        }
        finally { Environment.SetEnvironmentVariable(ScreenshotStore.DirEnvVar, old); }
    }
}
