using System.Text.RegularExpressions;

namespace Nightshift.Cli.Evals;

/// <summary>
/// <c>nightshift eval list | check | run</c>. Exit codes: <c>run</c> is 0 when the run completed (solved or not) and 2 when the eval
/// itself could not run; <c>check</c> is 0 for a valid case, 1 for an invalid one and 2 when it could not be checked.
/// </summary>
public static partial class EvalCommand
{
    public const string Help = """
        usage: nightshift eval list
               nightshift eval check <case-id> | --all  [--image <ref>]
               nightshift eval run <case-id> [--mode host|sandbox] [--agent fake|claude] [--out <dir>] [--image <ref>]

        An eval gives an agent an issue on a repo at a fixed commit, then judges its bundle with tests it never saw.
        Cases live in evals/cases/<id>/ (see evals/README.md).

          list     the cases and whether each parses
          check    prove a case is sound, with no agent: the base fails the held-out tests, the reference
                   solution passes them and the repo's own check. --all checks every case
          run      run the agent on the case, judge the result and write evals/results/<id>/<time>/

        options of run:
          --mode host|sandbox   where the agent works (default host: as you, on your own claude login, like
                                run-local; sandbox: in the claude workbench, needs CLAUDE_CODE_OAUTH_TOKEN)
          --agent claude|fake   claude (default) is the real CLI and spends model credit; fake applies the
                                case's reference.patch and spends nothing
          --out <dir>           where to write the report (default evals/results/<id>/<yyyyMMdd-HHmmss>)
          --image <ref>         the workbench image, pinned by digest (name@sha256:<64 hex>). The judge always
                                runs in Docker, so this is needed until nightshift.yml holds a real digest;
                                `bash images/workbench/build.sh` prints one
          --cases <dir>         another cases directory (default evals/cases)

        The judge runs in a workbench with no network, whatever the mode.
        WARNING: --mode host is not a sandbox; the agent runs as you, with permissions bypassed.
        Run the real Claude from a plain terminal, not from inside Claude Code.
        """;

    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken,
        EvalContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        var parsed = Parse(args);
        if (parsed.ShowHelp)
        {
            await stdout.WriteLineAsync(Help);
            return ExitCodes.Success;
        }

        if (parsed.Error is not null || parsed.Args is null)
        {
            await stderr.WriteLineAsync($"error: {parsed.Error}");
            await stderr.WriteLineAsync("run `nightshift eval --help` for the options.");
            return ExitCodes.Machinery;
        }

        var options = parsed.Args;
        var runner = new EvalRunner(context ?? new EvalContext(), stdout, stderr);
        try
        {
            switch (options.Command)
            {
                case "list":
                    return await runner.ListAsync(options.CasesDirectory);
                case "check":
                    return await CheckAsync(runner, options, stdout, stderr, cancellationToken);
                default:
                    var evalCase = await runner.LoadAsync(options.CaseId!, options.CasesDirectory);
                    return evalCase is null
                        ? ExitCodes.Machinery
                        : await runner.RunAsync(evalCase, new EvalRunOptions(options.Mode, options.Agent, options.Out, options.Image), cancellationToken);
            }
        }
        catch (EvalMachineryException e)
        {
            await stderr.WriteLineAsync($"error: {e.Message}");
            return ExitCodes.Machinery;
        }
        catch (OperationCanceledException)
        {
            await stderr.WriteLineAsync("cancelled");
            return ExitCodes.Machinery;
        }
    }

    private static async Task<int> CheckAsync(EvalRunner runner, EvalArgs options, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        var dir = options.CasesDirectory ?? EvalRunner.CasesDirectory(RunLocalCommand.FindNightshiftRoot() ?? string.Empty);
        var ids = options.All
            ? Directory.Exists(dir) ? Directory.GetDirectories(dir).Select(Path.GetFileName).Order(StringComparer.Ordinal).Select(n => n!).ToList() : []
            : [options.CaseId!];
        if (ids.Count == 0)
        {
            await stderr.WriteLineAsync($"error: there are no cases in {dir}");
            return ExitCodes.Machinery;
        }

        var worst = ExitCodes.Success;
        foreach (var id in ids)
        {
            await stdout.WriteLineAsync($"== {id}");
            var evalCase = await runner.LoadAsync(id, options.CasesDirectory);
            var code = evalCase is null ? ExitCodes.ShiftFailed : await runner.CheckAsync(evalCase, options.Image, cancellationToken);
            worst = Math.Max(worst, code);
        }

        return worst;
    }

    /// <summary>Parses the arguments after <c>eval</c>. Never throws.</summary>
    public static EvalParse Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return EvalParse.Fail("a subcommand is needed: list, check or run");
        }

        if (args[0] is "--help" or "-h" or "help")
        {
            return EvalParse.Help();
        }

        var command = args[0];
        if (command is not ("list" or "check" or "run"))
        {
            return EvalParse.Fail($"unknown subcommand \"{command}\" (use list, check or run)");
        }

        string? caseId = null;
        string? mode = null;
        string? agent = null;
        string? output = null;
        string? image = null;
        string? cases = null;
        var all = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 1; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h")
            {
                return EvalParse.Help();
            }

            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (caseId is not null)
                {
                    return EvalParse.Fail($"unexpected argument \"{arg}\"");
                }

                caseId = arg;
                continue;
            }

            string name = arg;
            string? value = null;
            var equals = arg.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0)
            {
                name = arg[..equals];
                value = arg[(equals + 1)..];
            }

            var allowed = command switch
            {
                "list" => new[] { "--cases" },
                "check" => ["--image", "--cases", "--all"],
                _ => new[] { "--mode", "--agent", "--out", "--image", "--cases" },
            };
            if (!allowed.Contains(name))
            {
                return EvalParse.Fail($"unknown option \"{name}\" for eval {command}");
            }

            if (!seen.Add(name))
            {
                return EvalParse.Fail($"{name} was given more than once");
            }

            if (name == "--all")
            {
                if (value is not null)
                {
                    return EvalParse.Fail("--all takes no value");
                }

                all = true;
                continue;
            }

            if (value is null)
            {
                if (i + 1 >= args.Count)
                {
                    return EvalParse.Fail($"{name} needs a value");
                }

                value = args[++i];
            }

            if (value.Length == 0)
            {
                return EvalParse.Fail($"{name} needs a non-empty value");
            }

            switch (name)
            {
                case "--mode":
                    if (value is not (EvalModes.Host or EvalModes.Sandbox))
                    {
                        return EvalParse.Fail("--mode must be host or sandbox");
                    }

                    mode = value;
                    break;
                case "--agent":
                    if (value is not (EvalAgents.Fake or EvalAgents.Claude))
                    {
                        return EvalParse.Fail("--agent must be fake or claude");
                    }

                    agent = value;
                    break;
                case "--out":
                    output = value;
                    break;
                case "--image":
                    image = value;
                    break;
                case "--cases":
                    cases = value;
                    break;
            }
        }

        if (command == "list" && caseId is not null)
        {
            return EvalParse.Fail("eval list takes no case id");
        }

        if (command == "run" && caseId is null)
        {
            return EvalParse.Fail("a case id is needed: nightshift eval run <case-id>");
        }

        if (command == "check" && (caseId is null) == !all)
        {
            return EvalParse.Fail(all ? "give a case id or --all, not both" : "a case id or --all is needed");
        }

        if (caseId is not null && !CaseIdPattern().IsMatch(caseId))
        {
            return EvalParse.Fail("a case id is kebab-case: lowercase letters, digits and single dashes");
        }

        return EvalParse.Ok(new EvalArgs(command, caseId, mode ?? EvalModes.Host, agent ?? EvalAgents.Claude, output, image, cases, all));
    }

    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*\z")]
    private static partial Regex CaseIdPattern();
}

/// <summary>The options of an <c>eval</c> subcommand.</summary>
public sealed record EvalArgs(string Command, string? CaseId, string Mode, string Agent, string? Out, string? Image, string? CasesDirectory, bool All);

/// <summary>Either the parsed arguments, an error message or a request for help.</summary>
public sealed record EvalParse(EvalArgs? Args, string? Error, bool ShowHelp)
{
    public static EvalParse Ok(EvalArgs args) => new(args, null, false);

    public static EvalParse Fail(string error) => new(null, error, false);

    public static EvalParse Help() => new(null, null, true);
}
