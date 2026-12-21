using System.Diagnostics;
using Sts2DevMcp.Services;

namespace Sts2DevMcp.Tests.PatchWatch;

/// <summary>A temporary workspace with a throwaway decompiled git repo and one mod repo.</summary>
public sealed class PatchWatchFixture : IDisposable
{
    /// <summary>Namespace every fixture type lives in.</summary>
    public const string Relics = "MegaCrit.Sts2.Core.Models.Relics";

    private readonly string _root = Directory.CreateTempSubdirectory("sts2-patch-").FullName;

    /// <summary>Creates the workspace folders and an empty decompiled repo.</summary>
    public PatchWatchFixture()
    {
        Ws = Workspace.At(_root);
        Directory.CreateDirectory(Path.Combine(_root, "sts2-dev-mcp"));
        Directory.CreateDirectory(Ws.DecompiledDir);
        Git(Ws.DecompiledDir, "init", "-q");
    }

    /// <summary>The temporary workspace.</summary>
    public Workspace Ws { get; }

    /// <summary>Deletes the workspace; git marks object files read-only, so attributes are reset first.</summary>
    public void Dispose()
    {
        foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_root, true);
    }

    /// <summary>Writes types and the version record into a branch folder; existing types stay.</summary>
    public void WriteVersion(string folder, string version, params (string Name, string Body)[] types)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Ws.DecompiledDir, folder, "sts2", Relics)).FullName;
        foreach (var (name, body) in types) File.WriteAllText(Path.Combine(dir, name + ".cs"), $"class {name}\n{{\n{body}\n}}\n");
        File.WriteAllText(Path.Combine(Ws.DecompiledDir, folder, "release_info.json"), $"{{\"version\":\"{version}\"}}");
    }

    /// <summary>Commits the decompiled repo and tags it.</summary>
    public void Commit(string tag)
    {
        CommitAll(Ws.DecompiledDir, tag);
        Tag(tag);
    }

    /// <summary>Tags the decompiled repo's current commit.</summary>
    public void Tag(string tag) => Git(Ws.DecompiledDir, "tag", tag);

    /// <summary>Creates the mod repo with a list of three relics.</summary>
    public string Mod(string minGameVersion)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "my-mod")).FullName;
        File.WriteAllText(Path.Combine(dir, "MyMod.csproj"), "<Project />");
        WriteManifest(dir, minGameVersion);
        WriteList(dir, "List.cs", "Anchor", "Lantern", "Pear");
        return dir;
    }

    /// <summary>Sets the mod's min_game_version.</summary>
    public void WriteManifest(string repo, string minGameVersion) =>
        File.WriteAllText(Path.Combine(repo, "MyMod.json"), $"{{\n  \"min_game_version\": \"{minGameVersion}\"\n}}\n");

    /// <summary>Writes a source file listing the given types.</summary>
    public void WriteList(string repo, string file, params string[] types) => File.WriteAllText(Path.Combine(repo, file),
        $"using {Relics}; class {Path.GetFileNameWithoutExtension(file)} {{ System.Type[] T = [{string.Join(", ", types.Select(t => $"typeof({t})"))}]; }}");

    /// <summary>Puts the mod under git with its current state as the first commit.</summary>
    public void CommitMod(string repo)
    {
        Git(repo, "init", "-q");
        CommitAll(repo, "first");
    }

    private static void CommitAll(string repo, string message)
    {
        Git(repo, "add", "-A");
        Git(repo, "-c", "user.email=t@localhost", "-c", "user.name=t", "-c", "commit.gpgsign=false", "commit", "-q", "-m", message);
    }

    private static void Git(string repo, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-C", repo }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {err}");
    }
}
