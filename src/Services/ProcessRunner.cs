using System.Diagnostics;
using System.Text;

namespace Sts2DevMcp.Services;

/// <summary>Result of one external process run with both streams captured.</summary>
public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut)
{
    public bool Succeeded => ExitCode == 0 && !TimedOut;
}

/// <summary>Runs the boilerplate scripts and command-line tools the server wraps, with a hard timeout.</summary>
public static class ProcessRunner
{
    /// <summary>Runs <paramref name="fileName"/> with <paramref name="arguments"/> and captures its output.</summary>
    public static async Task<ProcessResult> RunAsync(
        string fileName, IEnumerable<string> arguments, string? workingDirectory = null, int timeoutSeconds = 120,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            // children must never inherit the server's stdin: it is the mcp protocol stream, and a child that
            // reads it (python falling into its repl, a prompt) both hangs and eats client messages
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory ?? Directory.GetCurrentDirectory(),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return new ProcessResult(-1, "", $"failed to start {fileName}: {ex.Message}", false);
        }
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            return new ProcessResult(process.ExitCode, stdout.ToString(), stderr.ToString(), false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            return new ProcessResult(-1, stdout.ToString(), stderr.ToString() + $"\n[timed out after {timeoutSeconds}s]", true);
        }
    }

    /// <summary>Runs a PowerShell script with the boilerplate's conventions (no profile, bypass policy).</summary>
    public static Task<ProcessResult> RunPowerShellAsync(
        string scriptPath, IEnumerable<string> arguments, string? workingDirectory = null, int timeoutSeconds = 120,
        CancellationToken ct = default)
    {
        var shell = OperatingSystem.IsWindows() ? "powershell" : "pwsh";
        var args = new List<string> { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath };
        args.AddRange(arguments);
        return RunAsync(shell, args, workingDirectory, timeoutSeconds, ct);
    }
}
