using System.Globalization;
using System.Text.RegularExpressions;
using Nightshift.Core.Config;
using Nightshift.Queue;
using Npgsql;

namespace Nightshift.Cli;

/// <summary><c>nightshift enqueue</c>: puts one shift in the Postgres queue by hand (source "cli").</summary>
public static partial class EnqueueCommand
{
    public const string Help = """
        usage: nightshift enqueue --repo <owner/name> --issue <n> [--workbench <name>] [--base <branch>] [--config <path>]

        Queues one shift. The Dispatcher claims it, re-reads the issue and only runs it if the issue is
        still open, labelled nightshift:ready, not edited since, and the repo is in poller.repos.

          --repo <owner/name>   the GitHub repo (required)
          --issue <n>           the issue number (required)
          --workbench <name>    the workbench profile in nightshift.yml (default: claude)
          --base <branch>       the branch to start from (default: the repo's `base` in poller.repos, else main)
          --config <path>       nightshift.yml (default: $NIGHTSHIFT_CONFIG, else ./nightshift.yml)

        The database comes from NIGHTSHIFT_DB (or ConnectionStrings__Queue). Migrations are applied first.
        Exit code: 0 queued, 3 an equal shift already exists (nothing queued), 2 usage or setup error.
        """;

    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        TextWriter stdout,
        TextWriter stderr,
        Func<string, string?> getEnv,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        ArgumentNullException.ThrowIfNull(getEnv);

        var parsed = Parse(args);
        if (parsed.Help)
        {
            await stdout.WriteLineAsync(Help);
            return ExitCodes.Success;
        }

        if (parsed.Error is not null)
        {
            await stderr.WriteLineAsync($"error: {parsed.Error}");
            await stderr.WriteLineAsync("run `nightshift enqueue --help` for the options.");
            return ExitCodes.Machinery;
        }

        var connection = getEnv("NIGHTSHIFT_DB") ?? getEnv("ConnectionStrings__Queue");
        if (string.IsNullOrWhiteSpace(connection))
        {
            await stderr.WriteLineAsync("error: no database configured; set NIGHTSHIFT_DB (or ConnectionStrings__Queue) to a Postgres connection string");
            return ExitCodes.Machinery;
        }

        PlatformConfig config;
        var configPath = parsed.Config ?? getEnv("NIGHTSHIFT_CONFIG") ?? FindConfig();
        try
        {
            config = PlatformConfig.Load(configPath);
        }
        catch (PlatformConfigException e)
        {
            await stderr.WriteLineAsync($"error: {e.Message}");
            return ExitCodes.Machinery;
        }

        if (!config.Workbenches.TryGetValue(parsed.Workbench, out var workbench))
        {
            await stderr.WriteLineAsync($"error: the workbench \"{parsed.Workbench}\" is not defined in {configPath}");
            return ExitCodes.Machinery;
        }

        var repoConfig = config.FindRepo(parsed.Repo);
        var baseRef = parsed.Base ?? repoConfig?.Base ?? "main";
        try
        {
            QueueMigrator.Migrate(connection);
            await using var data = NpgsqlDataSource.Create(connection);
            var queue = new ShiftQueue(data);
            var result = await queue.EnqueueAsync(
                new EnqueueRequest(parsed.Repo, parsed.Issue, workbench.Account, workbench.Name, "cli", baseRef),
                cancellationToken);

            switch (result)
            {
                case Enqueued queued:
                    await stdout.WriteLineAsync($"queued shift {queued.Id:D} for {parsed.Repo.ToLowerInvariant()}#{parsed.Issue} (workbench {workbench.Name}, base {baseRef})");
                    if (repoConfig is null)
                    {
                        await stdout.WriteLineAsync($"note: {parsed.Repo} is not in poller.repos, so the Dispatcher will skip this shift");
                    }

                    return ExitCodes.Success;
                case Duplicate duplicate:
                    var existing = duplicate.ExistingId is { } id ? $" (existing shift {id:D})" : string.Empty;
                    await stdout.WriteLineAsync($"not queued: {duplicate.Reason}{existing}");
                    return ExitCodes.Duplicate;
                default:
                    return ExitCodes.Machinery;
            }
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
        {
            // The message of a connection failure can echo the connection string; show the kind of error only.
            await stderr.WriteLineAsync($"error: the queue database could not be used ({e.GetType().Name}); check NIGHTSHIFT_DB and that Postgres is running");
            return ExitCodes.Machinery;
        }
    }

    private static string FindConfig()
    {
        for (var dir = new DirectoryInfo(Directory.GetCurrentDirectory()); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, PlatformConfig.FileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return PlatformConfig.FileName;
    }

    private sealed record Options(string Repo, int Issue, string Workbench, string? Base, string? Config, bool Help, string? Error);

    private static Options Parse(IReadOnlyList<string> args)
    {
        string? repo = null;
        string? workbench = null;
        string? baseRef = null;
        string? config = null;
        int? issue = null;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h")
            {
                return new Options(string.Empty, 0, string.Empty, null, null, true, null);
            }

            if (arg is not ("--repo" or "--issue" or "--workbench" or "--base" or "--config"))
            {
                return Fail(arg.StartsWith('-') ? $"unknown option \"{arg}\"" : $"unexpected argument \"{arg}\"");
            }

            if (i + 1 >= args.Count || args[i + 1].Length == 0)
            {
                return Fail($"{arg} needs a value");
            }

            var value = args[++i];
            switch (arg)
            {
                case "--repo" when repo is null:
                    repo = value;
                    break;
                case "--workbench" when workbench is null:
                    workbench = value;
                    break;
                case "--base" when baseRef is null:
                    baseRef = value;
                    break;
                case "--config" when config is null:
                    config = value;
                    break;
                case "--issue" when issue is null:
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n == 0)
                    {
                        return Fail("--issue must be a whole number above zero");
                    }

                    issue = n;
                    break;
                default:
                    return Fail($"{arg} was given more than once");
            }
        }

        if (repo is null || !RepoName().IsMatch(repo))
        {
            return Fail(repo is null ? "--repo is required" : "--repo must look like owner/name");
        }

        if (issue is null)
        {
            return Fail("--issue is required");
        }

        if (baseRef is not null && (baseRef.StartsWith('-') || baseRef.Any(char.IsControl)))
        {
            return Fail("--base must be a branch name, not an option");
        }

        return new Options(repo, issue.Value, workbench ?? "claude", baseRef, config, false, null);
    }

    private static Options Fail(string error) => new(string.Empty, 0, string.Empty, null, null, false, error);

    [GeneratedRegex(@"^(?!\.{1,2}/)[A-Za-z0-9_.-]{1,100}/(?!\.{1,2}\z)[A-Za-z0-9_.-]{1,100}\z")]
    private static partial Regex RepoName();
}
