using System.Text;
using System.Text.RegularExpressions;
using Nightshift.Core.Git;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Nightshift.Core;

/// <summary>
/// The repo contract: <c>.nightshift.yml</c> at the root of a repo Nightshift works on, read from
/// the base commit so the agent cannot change the rules it is judged by. See CONTRIBUTING.md.
/// </summary>
public sealed partial record RepoContract(
    IReadOnlyDictionary<string, string> Commands,
    IReadOnlyList<string> ProtectedAdd,
    IReadOnlyList<string> ProtectedAllow,
    int MaxCommits)
{
    public const string FileName = ".nightshift.yml";
    public const int MaxBytes = 64 * 1024;
    public const int DefaultMaxCommits = 20;
    public const int MaxCommitsLimit = 50;
    public const int MaxCommandLength = 4096;
    public const int MaxCommandCount = 32;
    public const int MaxProtectedEntries = 256;
    public const int MaxProtectedEntryLength = 512;

    private static readonly string[] TopLevelKeys = ["version", "commands", "protected", "max_commits"];
    private static readonly string[] ProtectedKeys = ["add", "allow"];

    public string Setup => Commands["setup"];

    public string Check => Commands["check"];

    /// <summary>Parses the text of a <c>.nightshift.yml</c>, or throws every problem with it.</summary>
    /// <exception cref="RepoContractException">The contract is not valid.</exception>
    public static RepoContract Parse(string yaml)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        var size = Encoding.UTF8.GetByteCount(yaml);
        if (size > MaxBytes)
        {
            throw new RepoContractException([$"the file is {size} bytes; the limit is {MaxBytes} (64 KiB)"]);
        }

        var problems = new List<string>();
        YamlMappingNode? root = LoadRoot(yaml, problems);
        if (root is null)
        {
            throw new RepoContractException(problems);
        }

        var commands = new Dictionary<string, string>(StringComparer.Ordinal);
        var protectedAdd = new List<string>();
        var protectedAllow = new List<string>();
        var maxCommits = DefaultMaxCommits;
        var sawVersion = false;
        var sawCommands = false;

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
                case "commands":
                    sawCommands = true;
                    ReadCommands(valueNode, commands, problems);
                    break;
                case "protected":
                    ReadProtected(valueNode, protectedAdd, protectedAllow, problems);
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
                    problems.Add($"unknown key \"{Truncate(key)}\" (allowed: {string.Join(", ", TopLevelKeys)})");
                    break;
            }
        }

        if (!sawVersion)
        {
            problems.Add("version is required and must be 1");
        }

        if (!sawCommands)
        {
            problems.Add("commands is required");
        }
        else
        {
            foreach (var required in new[] { "setup", "check" })
            {
                if (!commands.ContainsKey(required))
                {
                    problems.Add($"commands.{required} is required");
                }
            }
        }

        if (problems.Count > 0)
        {
            throw new RepoContractException(problems);
        }

        return new RepoContract(commands, protectedAdd, protectedAllow, maxCommits);
    }

    /// <summary>
    /// Reads the contract from <paramref name="baseSha"/> with <c>git show</c>, never from the
    /// working tree, so edits made after the base commit cannot change what is read.
    /// </summary>
    /// <exception cref="RepoContractException">The file is missing, too large or invalid.</exception>
    public static async Task<RepoContract> ReadFromBaseAsync(
        string repoPath,
        string baseSha,
        CancellationToken cancellationToken = default)
    {
        if (!Sha().IsMatch(baseSha))
        {
            throw new RepoContractException(["the base must be a full 40-character commit id"]);
        }

        var spec = $"{baseSha}:{FileName}";
        var type = await GitRunner.RunAsync(repoPath, ["cat-file", "-t", spec], cancellationToken: cancellationToken);
        if (!type.Succeeded)
        {
            throw new RepoContractException(
                [$"the repo has no {FileName} at the base commit {baseSha[..7]}; add one (see CONTRIBUTING.md) and commit it"]);
        }

        if (type.StdOut.Trim() != "blob")
        {
            throw new RepoContractException([$"{FileName} at the base commit is not a regular file"]);
        }

        var length = await GitRunner.RunOrThrowAsync(repoPath, ["cat-file", "-s", spec], cancellationToken: cancellationToken);
        if (!long.TryParse(length, out var bytes) || bytes > MaxBytes)
        {
            throw new RepoContractException([$"the file is {length} bytes; the limit is {MaxBytes} (64 KiB)"]);
        }

        var text = await GitRunner.RunAsync(repoPath, ["show", spec], cancellationToken: cancellationToken);
        if (!text.Succeeded)
        {
            throw new RepoContractException([$"could not read {FileName} at the base commit: {text.StdErr.Trim()}"]);
        }

        return Parse(text.StdOut);
    }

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
            problems.Add(stream.Documents.Count == 0 ? "the file is empty" : "the file must hold exactly one YAML document");
            return null;
        }

        if (stream.Documents[0].RootNode is not YamlMappingNode root)
        {
            problems.Add("the top level must be a mapping with version, commands and so on");
            return null;
        }

        return root;
    }

    private static void ReadCommands(YamlNode node, Dictionary<string, string> commands, List<string> problems)
    {
        if (node is not YamlMappingNode map)
        {
            problems.Add("commands must be a mapping of names to command lines");
            return;
        }

        if (map.Children.Count > MaxCommandCount)
        {
            problems.Add($"commands has more than {MaxCommandCount} entries");
        }

        foreach (var (keyNode, valueNode) in map.Children)
        {
            if (keyNode is not YamlScalarNode { Value: { } name } || !CommandName().IsMatch(name))
            {
                problems.Add("a command name must be 1-64 letters, digits, underscores or dashes");
                continue;
            }

            if (!IsString(valueNode, out var line))
            {
                problems.Add($"commands.{name} must be a string");
            }
            else if (string.IsNullOrWhiteSpace(line))
            {
                problems.Add($"commands.{name} must not be empty");
            }
            else if (line.Length > MaxCommandLength || line.Contains('\0', StringComparison.Ordinal))
            {
                problems.Add($"commands.{name} must be at most {MaxCommandLength} characters and hold no NUL");
            }
            else
            {
                commands[name] = line;
            }
        }
    }

    private static void ReadProtected(YamlNode node, List<string> add, List<string> allow, List<string> problems)
    {
        if (node is not YamlMappingNode map)
        {
            problems.Add("protected must be a mapping with add and allow lists");
            return;
        }

        foreach (var (keyNode, valueNode) in map.Children)
        {
            if (keyNode is not YamlScalarNode { Value: { } key } || !ProtectedKeys.Contains(key))
            {
                var shown = keyNode is YamlScalarNode { Value: { } k } ? Truncate(k) : "?";
                problems.Add($"protected: unknown key \"{shown}\" (allowed: {string.Join(", ", ProtectedKeys)})");
                continue;
            }

            if (valueNode is not YamlSequenceNode sequence)
            {
                problems.Add($"protected.{key} must be a list of paths");
                continue;
            }

            if (sequence.Children.Count > MaxProtectedEntries)
            {
                problems.Add($"protected.{key} has more than {MaxProtectedEntries} entries");
                continue;
            }

            var target = key == "add" ? add : allow;
            foreach (var item in sequence.Children)
            {
                if (!IsString(item, out var path) || path.Trim().Length == 0)
                {
                    problems.Add($"protected.{key} entries must be non-empty strings");
                }
                else if (path.Length > MaxProtectedEntryLength || path.Any(char.IsControl))
                {
                    problems.Add($"protected.{key} entries must be at most {MaxProtectedEntryLength} characters with no control characters");
                }
                else
                {
                    target.Add(path);
                }
            }
        }
    }

    /// <summary>
    /// True for a YAML string. A plain (unquoted) scalar that YAML reads as a number, a boolean or
    /// null is not a string, so <c>setup: 5</c> and <c>setup: true</c> are refused. Quoted and block
    /// scalars are always strings.
    /// </summary>
    private static bool IsString(YamlNode node, out string value)
    {
        value = string.Empty;
        if (node is not YamlScalarNode scalar)
        {
            return false;
        }

        value = scalar.Value ?? string.Empty;
        if (scalar.Style != ScalarStyle.Plain)
        {
            return true;
        }

        return !NonStringPlain().IsMatch(value);
    }

    private static bool IsPlainInteger(YamlNode node, out long value)
    {
        value = 0;
        return node is YamlScalarNode { Style: ScalarStyle.Plain, Value: { } text }
            && PlainInteger().IsMatch(text)
            && long.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static string Truncate(string text) => text.Length <= 64 ? text : text[..64];

    [GeneratedRegex("^[0-9a-f]{40}\\z")]
    private static partial Regex Sha();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}\\z")]
    private static partial Regex CommandName();

    [GeneratedRegex("^[-+]?[0-9]+\\z")]
    private static partial Regex PlainInteger();

    // YAML 1.2 core schema: null, booleans, integers (decimal, octal, hex) and floats.
    [GeneratedRegex(@"^(|~|[Nn]ull|NULL|[Tt]rue|TRUE|[Ff]alse|FALSE|[-+]?[0-9]+|0o[0-7]+|0x[0-9a-fA-F]+|[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?|[-+]?\.(inf|Inf|INF)|\.(nan|NaN|NAN))\z")]
    private static partial Regex NonStringPlain();
}
