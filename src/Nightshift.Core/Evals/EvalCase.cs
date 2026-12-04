using System.Text;
using System.Text.RegularExpressions;
using Nightshift.Core.Config;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Nightshift.Core.Evals;

/// <summary>
/// An eval case: <c>evals/cases/&lt;id&gt;/case.yml</c> next to the issue, the repo at the fixed commit
/// and the held-out tests. It is parsed as strictly as the repo contract and every problem is reported
/// at once. See evals/README.md and docs/design.md ("Evals").
/// </summary>
/// <param name="Id">Kebab-case, and the name of the case's directory.</param>
/// <param name="Title">A short label for reports.</param>
/// <param name="Issue">The issue file, relative to the case directory.</param>
/// <param name="Repo">The directory holding the repo's files at the base commit, relative to the case directory.</param>
/// <param name="HeldOut">The directory of held-out files, relative to the case directory. They enter the judge only.</param>
/// <param name="HeldOutCommand">Run in the judge's checkout after the held-out files are copied in. Exit 0 means the hidden tests pass.</param>
/// <param name="Timeout">How long the agent phase may take, and the budget for each judge command.</param>
/// <param name="MaxCommits">Fewer commits than the repo contract allows, or null to use the contract's limit.</param>
/// <param name="Directory">The full path of the case directory.</param>
public sealed partial record EvalCase(
    string Id,
    string Title,
    string Issue,
    string Repo,
    string HeldOut,
    string HeldOutCommand,
    TimeSpan Timeout,
    int? MaxCommits,
    string Directory)
{
    public const string FileName = "case.yml";
    public const string ReferencePatchFileName = "reference.patch";
    public const int MaxBytes = 64 * 1024;
    public const int MaxIdLength = 64;
    public const int MaxTitleLength = 200;
    public const int MaxCommandLength = 4096;
    public const int MaxIssueBytes = 64 * 1024;
    public const int MaxCommitsLimit = RepoContract.MaxCommitsLimit;

    private static readonly string[] Keys =
        ["version", "id", "title", "issue", "repo", "held_out", "held_out_command", "timeout", "max_commits"];

    private static readonly TimeSpan LongestTimeout = TimeSpan.FromHours(6);

    public string IssuePath => Path.Combine(Directory, Issue);

    public string RepoPath => Path.Combine(Directory, Repo);

    public string HeldOutPath => Path.Combine(Directory, HeldOut);

    /// <summary>The reference solution: a patch that fixes the case. Used by <c>eval check</c> and <c>--agent fake</c>.</summary>
    public string ReferencePatchPath => Path.Combine(Directory, ReferencePatchFileName);

    public bool HasReferencePatch => File.Exists(ReferencePatchPath);

    /// <summary>
    /// Reads and checks the case in <paramref name="directory"/>: <c>case.yml</c>, then the files and
    /// directories it names.
    /// </summary>
    /// <exception cref="EvalCaseException">The case is not valid.</exception>
    public static EvalCase Load(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        var full = Path.GetFullPath(directory);
        if (!System.IO.Directory.Exists(full))
        {
            throw new EvalCaseException($"{full} is not a directory");
        }

        var file = Path.Combine(full, FileName);
        if (!File.Exists(file))
        {
            throw new EvalCaseException($"{FileName} is missing from {full}");
        }

        var info = new FileInfo(file);
        if (info.Length > MaxBytes)
        {
            throw new EvalCaseException($"{FileName} is {info.Length} bytes; the limit is {MaxBytes} (64 KiB)");
        }

        return Parse(File.ReadAllText(file, Encoding.UTF8), full);
    }

    /// <summary>Parses the text of a <c>case.yml</c> and checks the files it names under <paramref name="directory"/>.</summary>
    /// <exception cref="EvalCaseException">The case is not valid.</exception>
    public static EvalCase Parse(string yaml, string directory)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        var full = Path.GetFullPath(directory);
        var size = Encoding.UTF8.GetByteCount(yaml);
        if (size > MaxBytes)
        {
            throw new EvalCaseException([$"{FileName} is {size} bytes; the limit is {MaxBytes} (64 KiB)"]);
        }

        var problems = new List<string>();
        var root = LoadRoot(yaml, problems);
        if (root is null)
        {
            throw new EvalCaseException(problems);
        }

        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        var sawVersion = false;
        TimeSpan timeout = default;
        int? maxCommits = null;

        foreach (var (keyNode, valueNode) in root.Children)
        {
            if (keyNode is not YamlScalarNode { Value: { } key })
            {
                problems.Add("every top-level key must be a plain word");
                continue;
            }

            switch (key)
            {
                case "version":
                    sawVersion = true;
                    if (!IsPlainInteger(valueNode, out var version) || version != 1)
                    {
                        problems.Add("version must be 1");
                    }

                    break;
                case "id":
                case "title":
                case "issue":
                case "repo":
                case "held_out":
                case "held_out_command":
                    if (!IsString(valueNode, out var text) || text.Trim().Length == 0)
                    {
                        problems.Add($"{key} must be a non-empty string");
                    }
                    else
                    {
                        seen[key] = text;
                    }

                    break;
                case "timeout":
                    if (!IsString(valueNode, out var duration) || !PlatformConfigParser.TryDuration(duration, out timeout) || timeout > LongestTimeout)
                    {
                        problems.Add("timeout must be a duration such as 90s, 20m or 2h, at most 6h");
                        timeout = default;
                    }
                    else
                    {
                        seen[key] = duration;
                    }

                    break;
                case "max_commits":
                    if (!IsPlainInteger(valueNode, out var max) || max < 1 || max > MaxCommitsLimit)
                    {
                        problems.Add($"max_commits must be a whole number from 1 to {MaxCommitsLimit}");
                    }
                    else
                    {
                        maxCommits = (int)max;
                    }

                    break;
                default:
                    problems.Add($"unknown key \"{Truncate(key)}\" (allowed: {string.Join(", ", Keys)})");
                    break;
            }
        }

        if (!sawVersion)
        {
            problems.Add("version is required and must be 1");
        }

        foreach (var required in new[] { "id", "title", "issue", "repo", "held_out", "held_out_command", "timeout" })
        {
            if (!seen.ContainsKey(required) && !HasKey(root, required))
            {
                problems.Add($"{required} is required");
            }
        }

        CheckValues(seen, full, problems);

        if (problems.Count > 0)
        {
            throw new EvalCaseException(problems);
        }

        return new EvalCase(
            seen["id"],
            seen["title"].Trim(),
            seen["issue"],
            seen["repo"],
            seen["held_out"],
            seen["held_out_command"],
            timeout,
            maxCommits,
            full);
    }

    private static void CheckValues(Dictionary<string, string> seen, string directory, List<string> problems)
    {
        if (seen.TryGetValue("id", out var id))
        {
            if (!Kebab().IsMatch(id) || id.Length > MaxIdLength)
            {
                problems.Add($"id must be kebab-case (lowercase letters, digits and single dashes, at most {MaxIdLength} characters)");
            }
            else if (!string.Equals(id, Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), StringComparison.Ordinal))
            {
                problems.Add($"id \"{id}\" must match the case's directory name");
            }
        }

        if (seen.TryGetValue("title", out var title) && (title.Trim().Length > MaxTitleLength || title.Any(char.IsControl)))
        {
            problems.Add($"title must be at most {MaxTitleLength} characters with no control characters");
        }

        if (seen.TryGetValue("held_out_command", out var command)
            && (command.Length > MaxCommandLength || command.Contains('\0', StringComparison.Ordinal)))
        {
            problems.Add($"held_out_command must be at most {MaxCommandLength} characters and hold no NUL");
        }

        var issueOk = RelativePath(seen, "issue", problems);
        var repoOk = RelativePath(seen, "repo", problems);
        var heldOutOk = RelativePath(seen, "held_out", problems);

        if (issueOk)
        {
            var path = Path.Combine(directory, seen["issue"]);
            if (!File.Exists(path))
            {
                problems.Add($"issue: {seen["issue"]} is not a file in the case directory");
            }
            else
            {
                var length = new FileInfo(path).Length;
                if (length == 0)
                {
                    problems.Add($"issue: {seen["issue"]} is empty");
                }
                else if (length > MaxIssueBytes)
                {
                    problems.Add($"issue: {seen["issue"]} is {length} bytes; the limit is {MaxIssueBytes} (64 KiB)");
                }
            }
        }

        if (repoOk)
        {
            CheckRepo(Path.Combine(directory, seen["repo"]), seen["repo"], problems);
        }

        if (heldOutOk)
        {
            var path = Path.Combine(directory, seen["held_out"]);
            if (!System.IO.Directory.Exists(path))
            {
                problems.Add($"held_out: {seen["held_out"]} is not a directory in the case directory");
            }
            else if (!System.IO.Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Any())
            {
                problems.Add($"held_out: {seen["held_out"]} holds no files");
            }
        }

        if (repoOk && heldOutOk && Overlaps(seen["repo"], seen["held_out"]))
        {
            problems.Add("repo and held_out must be separate directories that do not contain each other: held-out files must never be part of the repo the agent sees");
        }

        if (issueOk && (Overlaps(seen["issue"], seen.GetValueOrDefault("repo") ?? "\0") || Overlaps(seen["issue"], seen.GetValueOrDefault("held_out") ?? "\0")))
        {
            problems.Add("issue must not be inside repo or held_out");
        }
    }

    private static void CheckRepo(string path, string shown, List<string> problems)
    {
        if (!System.IO.Directory.Exists(path))
        {
            problems.Add($"repo: {shown} is not a directory in the case directory");
            return;
        }

        if (System.IO.Directory.Exists(Path.Combine(path, ".git")) || File.Exists(Path.Combine(path, ".git")))
        {
            problems.Add($"repo: {shown} holds a .git; the runner builds the git history itself, so it must be plain files");
        }

        var contract = Path.Combine(path, RepoContract.FileName);
        if (!File.Exists(contract))
        {
            problems.Add($"repo: {shown} has no {RepoContract.FileName}; a case repo needs the contract (setup, check)");
            return;
        }

        try
        {
            _ = RepoContract.Parse(File.ReadAllText(contract, Encoding.UTF8));
        }
        catch (RepoContractException e)
        {
            foreach (var problem in e.Problems)
            {
                problems.Add($"repo: {RepoContract.FileName}: {problem}");
            }
        }
    }

    private static bool RelativePath(Dictionary<string, string> seen, string key, List<string> problems)
    {
        if (!seen.TryGetValue(key, out var value))
        {
            return false;
        }

        var segments = value.Split('/');
        if (Path.IsPathRooted(value)
            || value.Contains('\\', StringComparison.Ordinal)
            || value.Contains(':', StringComparison.Ordinal)
            || value.Any(char.IsControl)
            || segments.Any(s => s.Length == 0 || s == "." || s == ".."))
        {
            problems.Add($"{key} must be a relative path inside the case directory (no .., no leading slash, no backslash): \"{Truncate(value)}\"");
            return false;
        }

        return true;
    }

    private static bool Overlaps(string a, string b)
    {
        var left = a.TrimEnd('/') + "/";
        var right = b.TrimEnd('/') + "/";
        return left.StartsWith(right, StringComparison.Ordinal) || right.StartsWith(left, StringComparison.Ordinal);
    }

    private static bool HasKey(YamlMappingNode root, string key) =>
        root.Children.Keys.Any(k => k is YamlScalarNode { Value: { } v } && v == key);

    private static YamlMappingNode? LoadRoot(string yaml, List<string> problems)
    {
        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(yaml));
        }
        catch (YamlException e)
        {
            problems.Add($"not valid YAML: {e.Message}");
            return null;
        }
        catch (ArgumentException e)
        {
            problems.Add($"not valid YAML (a repeated key?): {e.Message}");
            return null;
        }

        if (stream.Documents.Count != 1)
        {
            problems.Add(stream.Documents.Count == 0 ? $"{FileName} is empty" : $"{FileName} must hold exactly one YAML document");
            return null;
        }

        if (stream.Documents[0].RootNode is not YamlMappingNode root)
        {
            problems.Add("the top level must be a mapping with version, id and so on");
            return null;
        }

        return root;
    }

    /// <summary>True for a YAML string: a plain scalar that YAML reads as a number, boolean or null is not one.</summary>
    private static bool IsString(YamlNode node, out string value)
    {
        value = string.Empty;
        if (node is not YamlScalarNode scalar)
        {
            return false;
        }

        value = scalar.Value ?? string.Empty;
        return scalar.Style != ScalarStyle.Plain || !NonStringPlain().IsMatch(value);
    }

    private static bool IsPlainInteger(YamlNode node, out long value)
    {
        value = 0;
        return node is YamlScalarNode { Style: ScalarStyle.Plain, Value: { } text }
            && PlainInteger().IsMatch(text)
            && long.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static string Truncate(string text) => text.Length <= 64 ? text : text[..64];

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*\\z")]
    private static partial Regex Kebab();

    [GeneratedRegex("^[-+]?[0-9]+\\z")]
    private static partial Regex PlainInteger();

    [GeneratedRegex(@"^(|~|[Nn]ull|NULL|[Tt]rue|TRUE|[Ff]alse|FALSE|[-+]?[0-9]+|0o[0-7]+|0x[0-9a-fA-F]+|[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?|[-+]?\.(inf|Inf|INF)|\.(nan|NaN|NAN))\z")]
    private static partial Regex NonStringPlain();
}
