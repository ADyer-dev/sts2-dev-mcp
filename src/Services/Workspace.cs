namespace Sts2DevMcp.Services;

/// <summary>
/// Locates the sts2mods workspace: the folder that holds the boilerplate, the decompiled reference repo and the
/// friction log. Resolved once at startup from <c>STS2MODS_ROOT</c> or by walking up from the server binary.
/// </summary>
public sealed class Workspace
{
    /// <summary>Server version reported in the MCP handshake.</summary>
    public const string ServerVersion = "0.4.0";

    /// <summary>Environment variable that pins the workspace root; set by scripts/install.ps1.</summary>
    public const string RootEnvVar = "STS2MODS_ROOT";

    /// <summary>Fixed reminder attached to every reference result; the decompiled code is not ours.</summary>
    public const string CopyrightReminder =
        "Mega Crit's copyrighted code: reference only. Do not copy it into a mod or redistribute it.";

    public string Root { get; }
    public string DecompiledDir => Path.Combine(Root, "decompiled");
    public string BoilerplateDir => Path.Combine(Root, "sts2-mod-boilerplate");
    /// <summary>The thumbnail every mod made from the boilerplate starts with.</summary>
    public string TemplateImagePath => Path.Combine(BoilerplateDir, "BoilerplateMod", "mod_image.png");
    public string DocsDir => Path.Combine(BoilerplateDir, "docs");
    public string ScriptsDir => Path.Combine(BoilerplateDir, "scripts");
    public string FrictionLogPath => Path.Combine(Root, ".claude", "friction-log.jsonl");
    public string CacheDir => Path.Combine(Root, "sts2-dev-mcp", ".cache");

    /// <summary>
    /// Folder the pck extraction tools unpack <paramref name="pckPath"/> into. Keyed by branch so the live and a beta
    /// install, whose packs share the file name SlayTheSpire2.pck, never overwrite each other's tables:
    /// <c>.cache/pck/SlayTheSpire2</c> for main (the layout older caches already have), <c>SlayTheSpire2-&lt;branch&gt;</c>
    /// for other branches, and <c>&lt;name&gt;-&lt;path hash&gt;</c> for a pck that is not a branch install (a mod's pack).
    /// </summary>
    public string PckCacheDir(string pckPath, string? branch)
    {
        var name = Path.GetFileNameWithoutExtension(pckPath);
        string key;
        if (branch is null)
        {
            var full = Path.GetFullPath(pckPath).ToLowerInvariant();
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(full)))[..8].ToLowerInvariant();
            key = $"{name}-{hash}";
        }
        else key = branch == "main" ? name : $"{name}-{branch}";
        return Path.Combine(CacheDir, "pck", key);
    }

    private Workspace(string root) => Root = root;

    /// <summary>A workspace at a known folder, without discovery; tests use it with a temporary one.</summary>
    public static Workspace At(string root) => new(Path.GetFullPath(root));

    /// <summary>
    /// Finds the workspace root. Order: <c>STS2MODS_ROOT</c>, then the first ancestor of the executable or the
    /// current directory that contains both <c>decompiled</c> and <c>sts2-mod-boilerplate</c>.
    /// </summary>
    public static Workspace Discover()
    {
        var pinned = Environment.GetEnvironmentVariable(RootEnvVar);
        if (!string.IsNullOrWhiteSpace(pinned) && Directory.Exists(pinned))
            return new Workspace(Path.GetFullPath(pinned));

        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "sts2-mod-boilerplate")) &&
                    Directory.Exists(Path.Combine(dir.FullName, "decompiled")))
                    return new Workspace(dir.FullName);
            }
        }

        throw new InvalidOperationException(
            $"Workspace root not found. Set {RootEnvVar} to the folder containing sts2-mod-boilerplate and decompiled.");
    }

    /// <summary>
    /// Refuses to run if the decompiled repo ever gained a remote; that repo must never leave the machine.
    /// </summary>
    public void AssertDecompiledHasNoRemote()
    {
        var config = Path.Combine(DecompiledDir, ".git", "config");
        if (File.Exists(config) && File.ReadAllText(config).Contains("[remote ", StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"{DecompiledDir} has a git remote configured. The decompiled reference must stay local; remove the remote before using reference tools.");
    }
}
