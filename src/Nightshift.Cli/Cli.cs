namespace Nightshift.Cli;

/// <summary>Hand-written subcommand dispatch: <c>run-local</c> and a <c>doctor</c> stub.</summary>
public static class Cli
{
    public const string Usage = """
        usage: nightshift <command> [options]

        commands:
          run-local   run one shift in host mode against a local git repo and an issue file
          doctor      (use `npx task doctor`)

        run `nightshift run-local --help` for the options of run-local.
        """;

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        if (args.Length == 0)
        {
            await stderr.WriteLineAsync(Usage);
            return ExitCodes.Machinery;
        }

        switch (args[0])
        {
            case "run-local":
                var parsed = RunLocalOptions.Parse(args[1..]);
                if (parsed.ShowHelp)
                {
                    await stdout.WriteLineAsync(RunLocalOptions.Help);
                    return ExitCodes.Success;
                }

                if (parsed.Options is null)
                {
                    await stderr.WriteLineAsync($"error: {parsed.Error}");
                    await stderr.WriteLineAsync("run `nightshift run-local --help` for the options.");
                    return ExitCodes.Machinery;
                }

                return await RunLocalCommand.ExecuteAsync(parsed.Options, stdout, stderr, cancellationToken);
            case "doctor":
                await stdout.WriteLineAsync("use npx task doctor");
                return ExitCodes.Success;
            case "--help" or "-h" or "help":
                await stdout.WriteLineAsync(Usage);
                return ExitCodes.Success;
            default:
                await stderr.WriteLineAsync($"error: unknown command \"{args[0]}\"");
                await stderr.WriteLineAsync(Usage);
                return ExitCodes.Machinery;
        }
    }
}

/// <summary>0 for a shift that finished (changes or none), 1 for a shift that failed, 2 for usage or machinery errors.</summary>
public static class ExitCodes
{
    public const int Success = 0;
    public const int ShiftFailed = 1;
    public const int Machinery = 2;
}
