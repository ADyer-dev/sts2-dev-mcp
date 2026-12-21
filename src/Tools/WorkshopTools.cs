using ModelContextProtocol;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using Sts2DevMcp.Services;

namespace Sts2DevMcp.Tools;

/// <summary>One row of the Workshop prerequisites table. A required row that is not ok blocks the deploy.</summary>
public sealed record WorkshopCheckItem(string Item, bool Ok, bool Required, string Detail);

/// <summary>Result of <c>workshop_check_prerequisites</c>; also written to <c>dist/workshop-prerequisites.json</c> for the deploy hook.</summary>
public sealed record WorkshopPrerequisitesResult(
    bool Ready, string RepoPath, string ModId, string Version, long? ItemId, bool FirstPublish,
    WorkshopCheckItem[] Items, string CheckedAt, string StampPath, string NextStep);

/// <summary>Result of <c>workshop_package</c>: what was staged under <c>dist/</c> and the listing the uploader would send.</summary>
public sealed record WorkshopPackageResult(
    string ModId, string Version, string ZipPath, string WorkspacePath, string ListingSource, JsonElement Listing,
    long? ItemId, string? UnmappedDependencies, string Output);

/// <summary>Result of <c>workshop_deploy</c>. <c>Uploaded</c> is false for a dry run.</summary>
public sealed record WorkshopDeployResult(
    bool Uploaded, bool DryRun, string ModId, string Version, long? ItemId, string? ItemUrl, string? Persona,
    bool LegalAgreementPending, bool ItemIdWrittenToRepo, string WorkspacePath, JsonElement Listing, string Command, string UploaderOutput);

/// <summary>
/// Steam Workshop publishing: prerequisites, packaging, upload. Packaging wraps the boilerplate's
/// <c>package-release.ps1</c> (stages under the repo's <c>dist/</c>, never the game folder); the upload wraps Mega
/// Crit's ModUploader. The upload is the only tool in the server whose effect leaves the machine, so it needs
/// <c>confirmUpload: true</c> per call and the client-side hook additionally requires a fresh passing
/// prerequisites stamp.
/// </summary>
[McpServerToolType]
public static class WorkshopTools
{
    private static readonly string[] Visibilities = ["private", "public", "unlisted", "friends", "friendsonly", "friends_only"];
    private static readonly string[] ContentDescriptors = ["nudity", "frequent_violence", "adult_only", "gratuitous_nudity", "general_mature"];

    /// <summary>Steam rejects preview images of 1 MB and above; the check uses the decimal bound to stay on the safe side.</summary>
    private const long MaxImageBytes = 1_000_000;

    private const int PackageTimeoutSeconds = 900;
    private const int UploadTimeoutSeconds = 900;

    private static readonly JsonSerializerOptions StampJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [McpServerTool(Name = "workshop_check_prerequisites"), Description(
        "Check everything a Steam Workshop upload of a mod needs and write the result to <repo>/dist/workshop-prerequisites.json " +
        "(the deploy hook requires a fresh passing stamp). Rows: mod repo shape, committed workshop/workshop.json listing " +
        "(title, description, visibility, numeric dependencies, content descriptors), preview image under 1 MB, thumbnail replaced (a reminder when it is still the boilerplate's), " +
        "workshop/mod_id.txt (update vs first publish), ModUploader install, Steam client running and logged in, .NET SDK, " +
        "package script. Nothing is built or uploaded.")]
    public static async Task<WorkshopPrerequisitesResult> CheckPrerequisites(
        Workspace ws,
        [Description("Mod repo folder (holds <Id>.csproj, <Id>.json and workshop/)")] string repoPath,
        CancellationToken ct)
    {
        return await Evaluate(ws, ModRepo.Open(repoPath), ct);
    }

    [McpServerTool(Name = "workshop_package"), Description(
        "Build and stage a mod for release without touching the game: runs the boilerplate's package-release.ps1 with " +
        "-RepoRoot, producing dist/<Id>-<version>.zip and the ModUploader workspace dist/workshop/<Id>/ from the committed " +
        "workshop/ listing (workshop.json and mod_id.txt). Returns the listing the uploader would send. Nothing is uploaded.")]
    public static async Task<WorkshopPackageResult> Package(
        Workspace ws,
        [Description("Mod repo folder (holds <Id>.csproj and <Id>.json)")] string repoPath,
        [Description("Text for the item's change history; default 'Version <manifest version>' or the committed listing's changeNote")] string? changeNote = null,
        [Description("dotnet publish configuration; Release by default")] string configuration = "Release",
        CancellationToken ct = default)
    {
        var repo = ModRepo.Open(repoPath);
        var script = Path.Combine(ws.ScriptsDir, "package-release.ps1");
        if (!File.Exists(script)) throw new McpException($"package script not found at {script}; the boilerplate checkout is incomplete");

        var args = new List<string> { "-RepoRoot", repo.Root, "-Configuration", configuration };
        if (!string.IsNullOrWhiteSpace(changeNote)) { args.Add("-ChangeNote"); args.Add(changeNote); }
        var result = await ProcessRunner.RunPowerShellAsync(script, args, repo.Root, PackageTimeoutSeconds, ct);
        var output = (result.StdOut + result.StdErr).Trim();
        if (!result.Succeeded)
            throw new McpException($"package-release.ps1 failed (exit {result.ExitCode}):\n{Tail(output, 4000)}");

        var version = repo.ManifestVersion();
        var readmePath = Path.Combine(repo.WorkspacePath, "README.md");
        var readme = File.Exists(readmePath) ? File.ReadAllText(readmePath) : "";
        var unmapped = Regex.Match(readme, @"Add the workshop item ids for: ([^(\r\n]+)") is { Success: true } m ? m.Groups[1].Value.Trim() : null;
        var itemIdFile = Path.Combine(repo.WorkspacePath, "mod_id.txt");
        long? itemId = File.Exists(itemIdFile) && long.TryParse(File.ReadAllText(itemIdFile).Trim(), out var id) ? id : null;

        return new WorkshopPackageResult(
            repo.ModId, version, repo.ZipPath(version), repo.WorkspacePath,
            readme.Contains("Listing source: workshop/workshop.json") ? "workshop/workshop.json" : "manifest",
            ReadWorkspaceListing(repo), itemId, unmapped, Tail(output, 2000));
    }

    [McpServerTool(Name = "workshop_deploy"), Description(
        "Publish a mod to the Steam Workshop with Mega Crit's ModUploader: re-checks prerequisites, packages the mod " +
        "(unless skipPackage reuses the existing dist/workshop/<Id> workspace), then runs 'ModUploader upload -w <workspace>'. " +
        "Creates a new item when workshop/mod_id.txt is absent and writes the new id there; otherwise updates that item. " +
        "This leaves the machine: confirmUpload must be true and only after the owner approved this specific upload. " +
        "dryRun does everything except the upload and needs no confirmation.")]
    public static async Task<WorkshopDeployResult> Deploy(
        Workspace ws,
        [Description("Mod repo folder (holds <Id>.csproj, <Id>.json and workshop/)")] string repoPath,
        [Description("Text for the item's change history, e.g. 'v0.3.0: shared color picker'")] string changeNote,
        [Description("Must be true to upload; the owner must have approved this upload first")] bool confirmUpload = false,
        [Description("Check, package and print the command without uploading")] bool dryRun = false,
        [Description("Reuse the existing workspace from a previous workshop_package call instead of rebuilding")] bool skipPackage = false,
        CancellationToken ct = default)
    {
        var repo = ModRepo.Open(repoPath);
        if (string.IsNullOrWhiteSpace(changeNote))
            throw new McpException("changeNote is required: it is shown in the item's change history");
        if (!dryRun && !confirmUpload)
            throw new McpException("refusing to upload: confirmUpload must be true, and only after the owner approved this upload. use dryRun: true to rehearse.");

        var prereqs = await Evaluate(ws, repo, ct);
        if (!prereqs.Ready)
            throw new McpException("prerequisites not met: " + string.Join("; ",
                prereqs.Items.Where(i => i.Required && !i.Ok).Select(i => $"{i.Item}: {i.Detail}")));

        if (skipPackage)
        {
            if (!File.Exists(Path.Combine(repo.WorkspacePath, "workshop.json")))
                throw new McpException($"skipPackage: no workspace at {repo.WorkspacePath}; run workshop_package first");
            SetWorkspaceChangeNote(repo, changeNote);
        }
        else
        {
            await Package(ws, repoPath, changeNote, "Release", ct);
        }

        var listing = ReadWorkspaceListing(repo);
        var uploader = ModUploader.Locate();
        var command = $"\"{uploader.Path}\" upload -w \"{repo.WorkspacePath}\"";
        var version = repo.ManifestVersion();
        var knownId = repo.ReadItemId();

        if (dryRun)
            return new WorkshopDeployResult(false, true, repo.ModId, version, knownId, ItemUrl(knownId), null, false, false,
                repo.WorkspacePath, listing, command, "dry run: nothing was uploaded");

        var outcome = await ModUploader.UploadAsync(uploader.Path!, repo.WorkspacePath, UploadTimeoutSeconds, ct);
        var uploaderOutput = Tail((outcome.Process.StdOut + outcome.Process.StdErr).Trim(), 3000);
        if (!outcome.Succeeded)
            throw new McpException($"upload failed: {outcome.Failure}\n{uploaderOutput}\nmod-uploader.log next to the uploader holds the full run.");

        // a first upload creates the item; record the id so the next upload updates instead of creating a duplicate
        var wrote = false;
        if (outcome.ItemId is long newId && knownId != newId) { repo.WriteItemId(newId); wrote = true; }

        return new WorkshopDeployResult(true, false, repo.ModId, version, outcome.ItemId, ItemUrl(outcome.ItemId), outcome.Persona,
            outcome.LegalAgreementPending, wrote, repo.WorkspacePath, listing, command, uploaderOutput);
    }

    /// <summary>Builds the prerequisites table and writes the stamp the deploy hook reads.</summary>
    private static async Task<WorkshopPrerequisitesResult> Evaluate(Workspace ws, ModRepo repo, CancellationToken ct)
    {
        var items = new List<WorkshopCheckItem>();
        var version = repo.ManifestVersion();
        items.Add(new WorkshopCheckItem("mod repo", version.Length > 0, true,
            version.Length > 0 ? $"{repo.ModId} {version} at {repo.Root}" : $"manifest {repo.ModId}.json has no version"));

        var (listingOk, listingDetail, visibility) = ValidateListing(repo);
        items.Add(new WorkshopCheckItem("workshop listing (workshop/workshop.json)", listingOk, true, listingDetail));

        if (!File.Exists(repo.ImagePath))
            items.Add(new WorkshopCheckItem("preview image", false, true, $"missing {repo.ModId}/mod_image.png; the uploader sends it as the item preview"));
        else
        {
            var bytes = new FileInfo(repo.ImagePath).Length;
            items.Add(new WorkshopCheckItem("preview image", bytes < MaxImageBytes, true,
                bytes < MaxImageBytes ? $"{repo.ModId}/mod_image.png, {bytes:N0} bytes" : $"{repo.ModId}/mod_image.png is {bytes:N0} bytes; steam rejects previews of 1 MB and above"));
        }

        // a reminder, not a blocker: the owner may ship the template image on purpose
        var templateImage = repo.HasTemplateImage(ws.TemplateImagePath);
        items.Add(new WorkshopCheckItem("thumbnail", !templateImage, false,
            templateImage ? $"{repo.ModId}/mod_image.png is still the boilerplate thumbnail; replace it before shipping" : "not the boilerplate thumbnail"));

        long? itemId = null;
        try
        {
            itemId = repo.ReadItemId();
            items.Add(new WorkshopCheckItem("workshop item id (workshop/mod_id.txt)", true, false,
                itemId is null ? "absent: this is a first publish, the upload creates a new item and the id is written to workshop/mod_id.txt afterwards"
                               : $"updates item {itemId} ({ItemUrl(itemId)})"));
        }
        catch (McpException ex) { items.Add(new WorkshopCheckItem("workshop item id (workshop/mod_id.txt)", false, true, ex.Message)); }
        var firstPublish = itemId is null;

        items.Add(new WorkshopCheckItem("workshop legal agreement", !firstPublish, false,
            firstPublish
                ? $"a new item cannot be made visible until the account accepts {ModUploader.LegalAgreementUrl} once in a browser; the uploader prints the same link"
                : "already published once; the agreement was needed for that item's visibility"));

        if (firstPublish && string.Equals(visibility, "public", StringComparison.OrdinalIgnoreCase))
            items.Add(new WorkshopCheckItem("first publish visibility", false, false,
                "listing sets visibility public on a first publish; chapter 11 recommends private first, verify in steam, then flip to public"));

        var uploader = ModUploader.Locate();
        items.Add(new WorkshopCheckItem("ModUploader", uploader.Found, true,
            uploader.Found ? $"{uploader.Path} (version {uploader.Version ?? "unknown"}, via {uploader.Source})" : uploader.Source));

        var steam = SteamClient.Probe();
        items.Add(new WorkshopCheckItem("steam client", !steam.Verified || steam.LoggedIn, true, steam.Detail));

        var dotnet = await ProcessRunner.RunAsync("dotnet", ["--version"], null, 30, ct);
        items.Add(new WorkshopCheckItem(".NET SDK", dotnet.Succeeded, true,
            dotnet.Succeeded ? dotnet.StdOut.Trim() : "dotnet not found; the package step runs dotnet publish"));

        var script = Path.Combine(ws.ScriptsDir, "package-release.ps1");
        items.Add(new WorkshopCheckItem("package script", File.Exists(script), true,
            File.Exists(script) ? script : $"missing {script}; the boilerplate checkout is incomplete"));

        var ready = items.Where(i => i.Required).All(i => i.Ok);
        var blockers = items.Where(i => i.Required && !i.Ok).Select(i => i.Item).ToArray();
        var nextStep = ready
            ? "ready: optionally workshop_package to review the staged listing, then workshop_deploy with a changeNote and confirmUpload: true once the owner approves the upload"
            : "fix: " + string.Join(", ", blockers) + "; then run workshop_check_prerequisites again";
        if (templateImage)
            nextStep = $"remind the owner to replace the boilerplate thumbnail at {repo.ImagePath} before shipping, and ask whether to stop for that; {nextStep}";

        var result = new WorkshopPrerequisitesResult(ready, repo.Root, repo.ModId, version, itemId, firstPublish, items.ToArray(),
            DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"), repo.PrerequisiteStampPath, nextStep);

        // the stamp is what the pre-tool hook checks; dist/ is build output and never committed
        Directory.CreateDirectory(repo.DistDir);
        File.WriteAllText(repo.PrerequisiteStampPath, JsonSerializer.Serialize(result, StampJson));
        return result;
    }

    /// <summary>Validates the committed listing against what the uploader accepts, so a bad file fails here and not mid-upload.</summary>
    private static (bool ok, string detail, string? visibility) ValidateListing(ModRepo repo)
    {
        if (!File.Exists(repo.ListingPath))
            return (false, "missing: commit workshop/workshop.json with title, description, visibility, tags, dependencies (numeric workshop item ids) and contentDescriptors; template at sts2-mod-boilerplate/workshop/workshop.json", null);

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(repo.ListingPath));
            root = doc.RootElement.Clone();
        }
        catch (JsonException ex) { return (false, $"invalid json: {ex.Message}", null); }
        if (root.ValueKind != JsonValueKind.Object) return (false, "must be a json object", null);

        string? Str(string key) => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var problems = new List<string>();
        var title = Str("title");
        var description = Str("description");
        var visibility = Str("visibility");

        if (string.IsNullOrWhiteSpace(title)) problems.Add("title is empty");
        else if (title.Trim() == "Boilerplate Mod") problems.Add("title is still the boilerplate placeholder");
        if (string.IsNullOrWhiteSpace(description)) problems.Add("description is empty");
        else if (description.Contains("One-line pitch")) problems.Add("description still holds the template placeholder text");
        if (visibility is null || !Visibilities.Contains(visibility.Trim().ToLowerInvariant()))
            problems.Add($"visibility must be private, public, unlisted or friends_only (got '{visibility}')");

        var dependencyCount = 0;
        if (root.TryGetProperty("dependencies", out var deps))
        {
            if (deps.ValueKind != JsonValueKind.Array || deps.EnumerateArray().Any(d => d.ValueKind != JsonValueKind.Number))
                problems.Add("dependencies must be numeric workshop item ids (BaseLib is 3737335127), not manifest ids");
            else dependencyCount = deps.GetArrayLength();
        }
        if (root.TryGetProperty("tags", out var tags) && (tags.ValueKind != JsonValueKind.Array || tags.EnumerateArray().Any(t => t.ValueKind != JsonValueKind.String)))
            problems.Add("tags must be an array of strings");
        if (root.TryGetProperty("contentDescriptors", out var descriptors))
        {
            if (descriptors.ValueKind != JsonValueKind.Array || descriptors.EnumerateArray().Any(d => d.ValueKind != JsonValueKind.String || !ContentDescriptors.Contains(d.GetString())))
                problems.Add("contentDescriptors must be an array of: " + string.Join(", ", ContentDescriptors));
        }

        return problems.Count == 0
            ? (true, $"'{title}', visibility {visibility}, {dependencyCount} required item(s)", visibility)
            : (false, string.Join("; ", problems), visibility);
    }

    private static JsonElement ReadWorkspaceListing(ModRepo repo)
    {
        var path = Path.Combine(repo.WorkspacePath, "workshop.json");
        if (!File.Exists(path)) throw new McpException($"the package step produced no {path}");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.Clone();
    }

    /// <summary>Rewrites changeNote in an existing workspace so skipPackage still ships the note the caller asked for.</summary>
    private static void SetWorkspaceChangeNote(ModRepo repo, string changeNote)
    {
        var path = Path.Combine(repo.WorkspacePath, "workshop.json");
        var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new McpException($"{path} is not a json object");
        node["changeNote"] = changeNote;
        File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    private static string? ItemUrl(long? itemId) => itemId is null ? null : $"https://steamcommunity.com/sharedfiles/filedetails/?id={itemId}";

    private static string Tail(string text, int max) => text.Length <= max ? text : "..." + text[^max..];
}
