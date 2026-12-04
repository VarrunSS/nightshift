using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Nightshift.Gatekeeper;

/// <summary>Asks the scanner binary for its version. A seam so tests do not need a real gitleaks.</summary>
public interface IGitleaksProbe
{
    /// <summary>The version text (such as <c>8.30.1</c>), or null when gitleaks is missing or does not run.</summary>
    Task<string?> ReadVersionAsync(string gitleaksPath, CancellationToken cancellationToken);
}

/// <summary>Runs <c>gitleaks version</c>.</summary>
public sealed class ProcessGitleaksProbe : IGitleaksProbe
{
    public async Task<string?> ReadVersionAsync(string gitleaksPath, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(gitleaksPath, "version")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var name in info.Environment.Keys.Where(key => key.StartsWith("NIGHTSHIFT_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            info.Environment.Remove(name);
        }

        try
        {
            using var process = Process.Start(info);
            if (process is null)
            {
                return null;
            }

            process.StandardInput.Close();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            _ = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                cancellationToken.ThrowIfCancellationRequested();
                return null;
            }

            return process.ExitCode == 0 ? await stdout : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}

/// <summary>A <c>major.minor.patch</c> scanner version.</summary>
public readonly partial record struct ToolVersion(int Major, int Minor, int Patch)
{
    public static bool TryParse(string? text, out ToolVersion version)
    {
        version = default;
        var line = (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? string.Empty;
        var match = Pattern().Match(line);
        if (!match.Success)
        {
            return false;
        }

        version = new ToolVersion(
            int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture));
        return true;
    }

    public bool IsOlderThan(ToolVersion other) => (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch)) < 0;

    public override string ToString() => $"{Major}.{Minor}.{Patch}";

    [GeneratedRegex(@"^v?(\d{1,4})\.(\d{1,4})\.(\d{1,4})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}

/// <summary>
/// Checks, once at start, what the Gatekeeper cannot run without: the pinned scanner and its config.
/// Outside Development a failed check stops the service, because a Gatekeeper that cannot scan would
/// refuse everything or, worse, be mistaken for working. It also logs which repos are allow-listed
/// (names only: no token or key is ever read here).
/// </summary>
public sealed partial class GatekeeperStartupCheck(
    GatekeeperOptions options,
    IVerdictStore store,
    IHostEnvironment environment,
    IGitleaksProbe probe,
    ILogger<GatekeeperStartupCheck> log) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        await CheckGitleaksAsync(problems, cancellationToken);
        if (!File.Exists(options.ResolveGitleaksConfig()))
        {
            problems.Add($"the pinned gitleaks config is missing at {options.ResolveGitleaksConfig()}");
        }

        await CheckStoreAsync(problems, cancellationToken);
        if (string.IsNullOrWhiteSpace(options.WriteToken))
        {
            problems.Add("NIGHTSHIFT_GITHUB_WRITE_TOKEN is not set");
        }

        var allowed = options.AllowedRepos.Count == 0 ? "(none: every publish will be refused)" : string.Join(", ", options.AllowedRepos);
        LogAllowList(log, options.AllowedRepos.Count, allowed);
        if (string.IsNullOrWhiteSpace(options.DataDir))
        {
            LogNoDataDir(log);
        }

        if (problems.Count == 0)
        {
            return;
        }

        if (!environment.IsDevelopment())
        {
            throw new InvalidOperationException("the Gatekeeper cannot start: " + string.Join("; ", problems));
        }

        foreach (var problem in problems)
        {
            LogProblem(log, problem);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // A read of a key that cannot exist proves the store is reachable and its directory readable now, not at the first request.
    private async Task CheckStoreAsync(List<string> problems, CancellationToken cancellationToken)
    {
        try
        {
            _ = await store.GetAsync("startup-probe", 1, cancellationToken);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or VerdictStoreCorruptException)
        {
            problems.Add($"the verdict store cannot be read ({e.GetType().Name})");
        }
    }

    private async Task CheckGitleaksAsync(List<string> problems, CancellationToken cancellationToken)
    {
        if (!ToolVersion.TryParse(options.MinGitleaksVersion, out var minimum))
        {
            problems.Add($"Gatekeeper:MinGitleaksVersion '{options.MinGitleaksVersion}' is not a version");
            return;
        }

        var text = await probe.ReadVersionAsync(options.GitleaksPath, cancellationToken);
        if (text is null)
        {
            problems.Add($"gitleaks is missing or does not run (looked for '{options.GitleaksPath}'; need {minimum} or later)");
        }
        else if (!ToolVersion.TryParse(text, out var found))
        {
            problems.Add($"gitleaks printed a version this check cannot read (need {minimum} or later)");
        }
        else if (found.IsOlderThan(minimum))
        {
            problems.Add($"gitleaks {found} is older than the pinned {minimum}");
        }
        else
        {
            var shown = found.ToString();
            LogGitleaks(log, shown);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "gitleaks {Version} found")]
    private static partial void LogGitleaks(ILogger logger, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Allow-listed repos ({Count}): {Repos}")]
    private static partial void LogAllowList(ILogger logger, int count, string repos);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Gatekeeper:DataDir is not set: verdicts are kept in memory and are lost on restart")]
    private static partial void LogNoDataDir(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Start-up check failed (allowed only in Development): {Problem}")]
    private static partial void LogProblem(ILogger logger, string problem);
}
