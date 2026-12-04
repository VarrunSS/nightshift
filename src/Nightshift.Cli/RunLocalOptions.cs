using System.Globalization;

namespace Nightshift.Cli;

/// <summary>The options of <c>run-local</c>.</summary>
public sealed record RunLocalOptions(string Repo, string Issue, int Number, string? Base, string? Out)
{
    public const string Help = """
        usage: nightshift run-local --repo <path> --issue <file> [--number <n>] [--base <ref>] [--out <dir>]

        Runs one shift in host mode: the agent works in a temporary clone of the repo on a branch
        named nightshift/<shift-id>, and the output lands in docs/scratch/shifts/<shift-id>/.

          --repo <path>    a local git repository (required)
          --issue <file>   a Markdown file: the first line is "# Title", the rest is the body (required)
          --number <n>     the issue number to record (default 0)
          --base <ref>     the commit to start from (default: the repo's current HEAD)
          --out <dir>      where to put the output (default: docs/scratch/shifts/<shift-id>)

        WARNING: host mode is not a sandbox. The agent runs as you, on your own claude login,
        with permissions bypassed. Use it only on repos and issues you trust.
        """;

    /// <summary>Parses the arguments after <c>run-local</c>. Never throws: problems come back as an error message.</summary>
    public static ParseResult Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? repo = null;
        string? issue = null;
        string? baseRef = null;
        string? output = null;
        var number = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h")
            {
                return ParseResult.Help();
            }

            string name;
            string? value = null;
            var equals = arg.IndexOf('=', StringComparison.Ordinal);
            if (arg.StartsWith("--", StringComparison.Ordinal) && equals > 0)
            {
                name = arg[..equals];
                value = arg[(equals + 1)..];
            }
            else
            {
                name = arg;
            }

            if (name is not ("--repo" or "--issue" or "--number" or "--base" or "--out"))
            {
                return ParseResult.Fail(name.StartsWith('-')
                    ? $"unknown option \"{name}\""
                    : $"unexpected argument \"{name}\"");
            }

            if (!seen.Add(name))
            {
                return ParseResult.Fail($"{name} was given more than once");
            }

            if (value is null)
            {
                if (i + 1 >= args.Count)
                {
                    return ParseResult.Fail($"{name} needs a value");
                }

                value = args[++i];
            }

            if (value.Length == 0)
            {
                return ParseResult.Fail($"{name} needs a non-empty value");
            }

            switch (name)
            {
                case "--repo":
                    repo = value;
                    break;
                case "--issue":
                    issue = value;
                    break;
                case "--out":
                    output = value;
                    break;
                case "--base":
                    if (value.StartsWith('-') || value.Any(char.IsControl))
                    {
                        return ParseResult.Fail("--base must be a branch, tag or commit id, not an option");
                    }

                    baseRef = value;
                    break;
                case "--number":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number))
                    {
                        return ParseResult.Fail("--number must be a whole number, zero or more");
                    }

                    break;
            }
        }

        if (repo is null)
        {
            return ParseResult.Fail("--repo is required");
        }

        if (issue is null)
        {
            return ParseResult.Fail("--issue is required");
        }

        return ParseResult.Ok(new RunLocalOptions(repo, issue, number, baseRef, output));
    }
}

/// <summary>Either the parsed options, an error message or a request for help.</summary>
public sealed record ParseResult(RunLocalOptions? Options, string? Error, bool ShowHelp)
{
    public static ParseResult Ok(RunLocalOptions options) => new(options, null, false);

    public static ParseResult Fail(string error) => new(null, error, false);

    public static ParseResult Help() => new(null, null, true);
}
