using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Sts2DevMcp.Services;

/// <summary>Where Mega Crit's ModUploader was found, or why it was not.</summary>
public sealed record ModUploaderInfo(bool Found, string? Path, string? Version, string Source);

/// <summary>Parsed outcome of one <c>ModUploader upload</c> run.</summary>
/// <param name="Succeeded">Exit code 0 and the success line was printed.</param>
/// <param name="ItemId">Workshop item id the upload targeted or created.</param>
/// <param name="Persona">Steam persona the uploader logged in as.</param>
/// <param name="LegalAgreementPending">The uploader warned that the Workshop legal agreement still has to be accepted.</param>
/// <param name="Failure">One-line classification of a failure, null on success.</param>
/// <param name="Process">Captured exit code and output of the uploader run.</param>
public sealed record UploadOutcome(bool Succeeded, long? ItemId, string? Persona, bool LegalAgreementPending, string? Failure, ProcessResult Process);

/// <summary>
/// Locates and drives <c>ModUploader</c> (https://github.com/megacrit/sts2-mod-uploader). Resolution order:
/// <c>STS2_MOD_UPLOADER</c> (a file or its folder), the release zip's default location under
/// <c>%LOCALAPPDATA%\Programs\ModUploader</c>, then PATH. The uploader is always started from its own folder
/// because Steamworks reads <c>steam_appid.txt</c> from the working directory.
/// </summary>
public static class ModUploader
{
    public const string EnvVar = "STS2_MOD_UPLOADER";
    public const string ReleasesUrl = "https://github.com/megacrit/sts2-mod-uploader/releases";
    public const string LegalAgreementUrl = "https://steamcommunity.com/sharedfiles/workshoplegalagreement";

    private static string ExeName => OperatingSystem.IsWindows() ? "ModUploader.exe" : "ModUploader";

    public static ModUploaderInfo Locate()
    {
        var candidates = new List<(string path, string source)>();
        if (Environment.GetEnvironmentVariable(EnvVar) is { Length: > 0 } env)
        {
            candidates.Add((env, EnvVar));
            candidates.Add((Path.Combine(env, ExeName), EnvVar + " (folder)"));
        }
        if (OperatingSystem.IsWindows())
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            candidates.Add((Path.Combine(local, "Programs", "ModUploader", ExeName), "%LOCALAPPDATA%\\Programs\\ModUploader"));
        }
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add((Path.Combine(dir.Trim('"'), ExeName), "PATH"));

        foreach (var (path, source) in candidates)
        {
            if (!File.Exists(path)) continue;
            var full = Path.GetFullPath(path);
            return new ModUploaderInfo(true, full, ReadVersion(full), source);
        }
        return new ModUploaderInfo(false, null, null,
            $"not found: download a release from {ReleasesUrl} into %LOCALAPPDATA%\\Programs\\ModUploader or set {EnvVar}");
    }

    /// <summary>Runs <c>upload -w workspace</c> and classifies the result from the uploader's log lines.</summary>
    public static async Task<UploadOutcome> UploadAsync(string exePath, string workspace, int timeoutSeconds, CancellationToken ct)
    {
        var result = await ProcessRunner.RunAsync(exePath, ["upload", "-w", workspace], Path.GetDirectoryName(exePath), timeoutSeconds, ct);
        var text = result.StdOut + "\n" + result.StdErr;

        var persona = Regex.Match(text, @"Logged in as user '([^']*)'") is { Success: true } p ? p.Groups[1].Value : null;
        var success = Regex.Match(text, @"Successfully uploaded '.*' to the workshop with id (\d+)");
        long? itemId = success.Success ? long.Parse(success.Groups[1].Value)
            : Regex.Match(text, @"item ID (\d+)") is { Success: true } m ? long.Parse(m.Groups[1].Value) : null;
        var legal = text.Contains("accept the workshop legal agreement", StringComparison.OrdinalIgnoreCase);

        if (result.Succeeded && success.Success)
            return new UploadOutcome(true, itemId, persona, legal, null, result);

        string failure;
        if (result.TimedOut) failure = $"the uploader did not finish within {timeoutSeconds}s; steam may be waiting on a login or steam guard prompt";
        else if (text.Contains("Steam initialization failed", StringComparison.OrdinalIgnoreCase) || text.Contains("Steam initialization threw", StringComparison.OrdinalIgnoreCase))
            failure = "steam initialization failed: the steam client must be running and logged in on this machine";
        else if (text.Contains("but it doesn't exist", StringComparison.OrdinalIgnoreCase))
            failure = "the item id in workshop/mod_id.txt does not exist on the workshop (or is not visible to this account); fix or delete the file";
        else if (text.Contains("Failed to create workshop item", StringComparison.OrdinalIgnoreCase))
            failure = "steam refused to create the item; check the account can publish to the workshop";
        else
        {
            var lastError = text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Contains("[ERROR]", StringComparison.OrdinalIgnoreCase) || l.Contains("Error", StringComparison.Ordinal) || l.Contains("Failed", StringComparison.Ordinal));
            failure = lastError ?? $"uploader exited with code {result.ExitCode}";
        }
        return new UploadOutcome(false, itemId, persona, legal, failure, result);
    }

    private static string? ReadVersion(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return string.IsNullOrWhiteSpace(info.ProductVersion) ? info.FileVersion : info.ProductVersion;
        }
        catch { return null; }
    }
}
