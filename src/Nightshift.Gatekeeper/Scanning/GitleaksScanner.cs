using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Nightshift.Gatekeeper.Git;

namespace Nightshift.Gatekeeper.Scanning;

/// <summary>
/// Runs <c>gitleaks</c> with the Gatekeeper's own pinned config over the commits in the range, and
/// again over the commit messages (gitleaks scans patches, not messages). Any failure to run it is
/// reported as <see cref="ScanResult.Unavailable"/>, never as clean.
/// </summary>
/// <remarks>
/// NOT VERIFIED against a real gitleaks: the machine this was written on does not have it. The flags
/// follow gitleaks v8.19+ (<c>git</c> and <c>dir</c> subcommands, <c>--log-opts</c>, <c>--config</c>,
/// <c>--report-format</c>, <c>--report-path</c>, <c>--redact</c>, <c>--no-banner</c>, <c>--exit-code</c>).
/// </remarks>
public sealed class GitleaksScanner(GatekeeperOptions options, SafeGit git) : ISecretScanner
{
    private const int LeaksExitCode = 2;
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    public async Task<ScanResult> ScanAsync(ScanRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var config = options.ResolveGitleaksConfig();
        if (!File.Exists(config))
        {
            return ScanResult.Unavailable($"the pinned gitleaks config is missing at {config}");
        }

        var scratch = Path.Combine(options.ResolveWorkRoot(), "scan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            var findings = new List<string>();

            var patchReport = Path.Combine(scratch, "patches.json");
            var patches = await RunAsync(
                [
                    "git",
                    "--config", config,
                    "--log-opts", $"{request.BaseSha}..{request.HeadSha}",
                    "--no-banner", "--redact",
                    "--exit-code", LeaksExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "--report-format", "json",
                    "--report-path", patchReport,
                    request.RepoPath,
                ],
                patchReport,
                "the commits",
                findings,
                cancellationToken);
            if (patches is not null)
            {
                return ScanResult.Unavailable(patches);
            }

            var messages = Path.Combine(scratch, "messages");
            Directory.CreateDirectory(messages);
            foreach (var commit in request.Commits)
            {
                await File.WriteAllTextAsync(Path.Combine(messages, commit.Sha + ".txt"), commit.Message, Encoding.UTF8, cancellationToken);
            }

            var messageReport = Path.Combine(scratch, "messages.json");
            var failure = await RunAsync(
                [
                    "dir",
                    "--config", config,
                    "--no-banner", "--redact",
                    "--exit-code", LeaksExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "--report-format", "json",
                    "--report-path", messageReport,
                    messages,
                ],
                messageReport,
                "the commit messages",
                findings,
                cancellationToken);
            return failure is not null ? ScanResult.Unavailable(failure) : new ScanResult(true, findings, null);
        }
        finally
        {
            VerifiedClone.DeleteDirectory(scratch);
        }
    }

    /// <summary>Runs one gitleaks invocation. Returns null on success (findings appended), or the reason it could not run.</summary>
    private async Task<string?> RunAsync(
        List<string> args,
        string reportPath,
        string what,
        List<string> findings,
        CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(options.GitleaksPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        // The scanner gets no Nightshift secrets, and the same isolated git as everything else.
        foreach (var name in info.Environment.Keys.Where(key => key.StartsWith("NIGHTSHIFT_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            info.Environment.Remove(name);
        }

        foreach (var (name, value) in git.BuildEnvironment(null))
        {
            info.Environment[name] = value;
        }

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new InvalidOperationException("the process did not start");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return $"gitleaks could not be started ({e.Message})";
        }

        using (process)
        {
            process.StandardInput.Close();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                cancellationToken.ThrowIfCancellationRequested();
                return $"gitleaks timed out scanning {what}";
            }

            _ = await stdout;
            var error = await stderr;
            if (process.ExitCode == 0)
            {
                return null;
            }

            if (process.ExitCode != LeaksExitCode)
            {
                return $"gitleaks failed scanning {what} (exit {process.ExitCode}): {SafeGit.Shorten(git.Scrub(error), 300)}";
            }
        }

        return ReadReport(reportPath, what, findings);
    }

    private static string? ReadReport(string reportPath, string what, List<string> findings)
    {
        if (!File.Exists(reportPath))
        {
            return $"gitleaks reported leaks in {what} but wrote no report";
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(reportPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return $"gitleaks wrote an unreadable report for {what}";
            }

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var rule = Text(item, "RuleID");
                var file = Text(item, "File");
                var commit = Text(item, "Commit");
                var line = item.TryGetProperty("StartLine", out var start) && start.ValueKind == JsonValueKind.Number ? start.GetInt32() : 0;
                var where = commit.Length >= 7 ? $" in commit {commit[..7]}" : string.Empty;
                findings.Add($"{(rule.Length == 0 ? "secret" : rule)} in {what}: {file}:{line}{where}");
            }

            return findings.Count == 0 ? $"gitleaks exited with the leaks code but reported none for {what}" : null;
        }
        catch (JsonException)
        {
            return $"gitleaks wrote an unreadable report for {what}";
        }
    }

    private static string Text(JsonElement item, string name)
    {
        var text = item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
        return text.Length <= 200 ? text : text[..200];
    }
}
