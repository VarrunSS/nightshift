using System.Globalization;
using System.Text.RegularExpressions;
using Nightshift.Core.Config;
using Nightshift.Queue;
using Nightshift.Queue.Intake;
using Npgsql;

namespace Nightshift.Cli;

/// <summary><c>nightshift enqueue</c>: puts one shift in the Postgres queue by hand (source "cli").</summary>
public static partial class EnqueueCommand
{
    public const string Help = """
        usage: nightshift enqueue --repo <owner/name> --issue <n> [--workbench <name>] [--base <branch>] [--config <path>]

        Queues one shift. The repo must be in poller.repos (the allow-list shared with the webhook and the
        poller); otherwise nothing is queued. The Dispatcher then claims it, re-reads the issue and only runs
        it if the issue is still open, labelled nightshift:ready and not edited since.

          --repo <owner/name>   the GitHub repo (required)
          --issue <n>           the issue number (required)
          --workbench <name>    the workbench profile in nightshift.yml (default: the repo's `workbench` in poller.repos)
          --base <branch>       the branch to start from (default: the repo's `base` in poller.repos)
          --config <path>       nightshift.yml (default: $NIGHTSHIFT_CONFIG, else ./nightshift.yml)

        The database comes from NIGHTSHIFT_DB (or ConnectionStrings__Queue). Migrations are applied first.
        Exit code: 0 queued, 3 an equal shift already exists (nothing queued), 4 refused by the allow-list,
        2 usage or setup error.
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

        async Task<int> RefusedAsync(IntakeRefused refused)
        {
            if (refused.Kind == IntakeRefusal.RepoNotAllowed)
            {
                await stderr.WriteLineAsync($"refused: {parsed.Repo} is not in poller.repos in {configPath}; add it there to accept work for it");
                return ExitCodes.Refused;
            }

            await stderr.WriteLineAsync($"error: {refused.Reason} ({configPath})");
            return ExitCodes.Machinery;
        }

        try
        {
            // The same check as the webhook and the poller make, before a database connection is opened.
            var request = new IntakeRequest(parsed.Repo, parsed.Issue, "cli", Workbench: parsed.Workbench, BaseRef: parsed.Base);
            var early = new IntakeService(config, new NoQueue()).Check(request);
            if (early is not null)
            {
                return await RefusedAsync(early);
            }

            QueueMigrator.Migrate(connection);
            await using var data = NpgsqlDataSource.Create(connection);
            var intake = new IntakeService(config, new ShiftQueue(data));
            var result = await intake.SubmitAsync(request, cancellationToken);

            switch (result)
            {
                case IntakeQueued queued:
                    await stdout.WriteLineAsync($"queued shift {queued.Id:D} for {queued.Repo}#{parsed.Issue} (workbench {queued.Workbench}, base {queued.BaseRef})");
                    return ExitCodes.Success;
                case IntakeAlreadyQueued duplicate:
                    var existing = duplicate.ExistingId is { } id ? $" (existing shift {id:D})" : string.Empty;
                    await stdout.WriteLineAsync($"not queued: {duplicate.Reason}{existing}");
                    return ExitCodes.Duplicate;
                case IntakeRefused refused:
                    return await RefusedAsync(refused);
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

    /// <summary>Stands in for the queue when only the allow-list check is wanted.</summary>
    private sealed class NoQueue : IShiftEnqueuer
    {
        public Task<EnqueueResult> EnqueueAsync(EnqueueRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("the check must not queue anything");
    }

    private sealed record Options(string Repo, int Issue, string? Workbench, string? Base, string? Config, bool Help, string? Error);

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
                return new Options(string.Empty, 0, null, null, null, true, null);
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

        return new Options(repo, issue.Value, workbench, baseRef, config, false, null);
    }

    private static Options Fail(string error) => new(string.Empty, 0, null, null, null, false, error);

    [GeneratedRegex(@"^(?!\.{1,2}/)[A-Za-z0-9_.-]{1,100}/(?!\.{1,2}\z)[A-Za-z0-9_.-]{1,100}\z")]
    private static partial Regex RepoName();
}
