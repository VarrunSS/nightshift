using System.Globalization;
using System.Text.RegularExpressions;
using Nightshift.Core.Credentials;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Nightshift.Core.Config;

/// <summary>Strict reader of nightshift.yml: unknown keys are refused and all problems are collected.</summary>
internal static partial class PlatformConfigParser
{
    private static readonly string[] TopKeys = ["limits", "poller", "credentials", "workbenches"];
    private static readonly string[] LimitKeys = ["global", "per_repo", "per_account"];
    private static readonly string[] PollerKeys = ["cron", "repos"];
    private static readonly string[] RepoKeys = ["name", "base", "workbench", "trust"];
    private static readonly string[] WorkbenchKeys =
        ["agent", "auth", "model", "credentials", "image", "command", "memory", "cpus", "pids", "workspace", "timeout", "internal", "network"];

    public static PlatformConfig Parse(string yaml)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        var problems = new List<string>();
        var root = LoadRoot(yaml, problems);
        if (root is null)
        {
            throw new PlatformConfigException(problems);
        }

        LimitsConfig? limits = null;
        Dictionary<string, string>? credentials = null;
        Dictionary<string, WorkbenchProfile>? workbenches = null;
        YamlNode? pollerNode = null;
        YamlNode? workbenchNode = null;

        foreach (var (keyNode, valueNode) in root.Children)
        {
            if (keyNode is not YamlScalarNode { Value: { } key })
            {
                problems.Add("every top-level key must be a plain word");
                continue;
            }

            switch (key)
            {
                case "limits":
                    limits = ReadLimits(valueNode, problems);
                    break;
                case "poller":
                    pollerNode = valueNode;
                    break;
                case "credentials":
                    credentials = ReadCredentials(valueNode, problems);
                    break;
                case "workbenches":
                    workbenchNode = valueNode;
                    break;
                default:
                    problems.Add($"unknown key \"{Truncate(key)}\" (allowed: {string.Join(", ", TopKeys)})");
                    break;
            }
        }

        // Workbenches and the poller refer to credentials and workbenches, so they are read last,
        // whatever order the file lists them in.
        if (workbenchNode is not null)
        {
            workbenches = ReadWorkbenches(workbenchNode, credentials ?? [], problems);
        }

        PollerConfig? poller = null;
        if (pollerNode is not null)
        {
            poller = ReadPoller(pollerNode, workbenches?.Keys.ToHashSet(StringComparer.Ordinal) ?? [], problems);
        }

        if (limits is null && !problems.Any(p => p.StartsWith("limits", StringComparison.Ordinal)))
        {
            problems.Add("limits is required");
        }

        if (workbenchNode is null)
        {
            problems.Add("workbenches is required");
        }

        if (problems.Count > 0 || limits is null || workbenches is null)
        {
            throw new PlatformConfigException(problems.Count > 0 ? problems : ["the file is incomplete"]);
        }

        return new PlatformConfig(
            limits,
            poller ?? new PollerConfig("*/5 * * * *", []),
            credentials ?? [],
            workbenches);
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
            problems.Add("the top level must be a mapping with limits, poller, credentials and workbenches");
            return null;
        }

        return root;
    }

    private static LimitsConfig? ReadLimits(YamlNode node, List<string> problems)
    {
        if (node is not YamlMappingNode map)
        {
            problems.Add("limits must be a mapping with global, per_repo and per_account");
            return null;
        }

        var values = new Dictionary<string, int>();
        var before = problems.Count;
        foreach (var (keyNode, valueNode) in map.Children)
        {
            var key = (keyNode as YamlScalarNode)?.Value ?? "?";
            if (!LimitKeys.Contains(key))
            {
                problems.Add($"limits: unknown key \"{Truncate(key)}\" (allowed: {string.Join(", ", LimitKeys)})");
            }
            else if (!TryInt(valueNode, 1, 64, out var n))
            {
                problems.Add($"limits.{key} must be a whole number from 1 to 64");
            }
            else
            {
                values[key] = n;
            }
        }

        foreach (var required in LimitKeys.Where(k => !map.Children.ContainsKey(new YamlScalarNode(k))))
        {
            problems.Add($"limits.{required} is required");
        }

        return problems.Count > before
            ? null
            : new LimitsConfig(values["global"], values["per_repo"], values["per_account"]);
    }

    private static PollerConfig? ReadPoller(YamlNode node, HashSet<string> workbenchNames, List<string> problems)
    {
        if (node is not YamlMappingNode map)
        {
            problems.Add("poller must be a mapping with cron and repos");
            return null;
        }

        var cron = "*/5 * * * *";
        var repos = new List<PollerRepo>();
        foreach (var (keyNode, valueNode) in map.Children)
        {
            var key = (keyNode as YamlScalarNode)?.Value ?? "?";
            switch (key)
            {
                case "cron":
                    if (!TryString(valueNode, out var text)
                        || text.Split([' ', '	'], StringSplitOptions.RemoveEmptyEntries).Length != 5
                        || !Cronos.CronExpression.TryParse(text.Trim(), Cronos.CronFormat.Standard, out _))
                    {
                        problems.Add("poller.cron must be a valid cron expression with five fields (minute hour day-of-month month day-of-week)");
                    }
                    else
                    {
                        cron = text.Trim();
                    }

                    break;
                case "repos":
                    ReadRepos(valueNode, workbenchNames, repos, problems);
                    break;
                default:
                    problems.Add($"poller: unknown key \"{Truncate(key)}\" (allowed: {string.Join(", ", PollerKeys)})");
                    break;
            }
        }

        return new PollerConfig(cron, repos);
    }

    private static void ReadRepos(YamlNode node, HashSet<string> workbenchNames, List<PollerRepo> repos, List<string> problems)
    {
        if (node is not YamlSequenceNode list)
        {
            problems.Add("poller.repos must be a list");
            return;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        foreach (var item in list.Children)
        {
            var where = $"poller.repos[{index++}]";
            if (item is not YamlMappingNode map)
            {
                problems.Add($"{where} must be a mapping with name, base, workbench and trust");
                continue;
            }

            string? name = null;
            var baseRef = "main";
            var workbench = "claude";
            var trust = RepoTrust.Sandbox;
            var bad = false;
            foreach (var (keyNode, valueNode) in map.Children)
            {
                var key = (keyNode as YamlScalarNode)?.Value ?? "?";
                switch (key)
                {
                    case "name":
                        if (!TryString(valueNode, out var n) || !RepoName().IsMatch(n))
                        {
                            problems.Add($"{where}.name must look like owner/name");
                            bad = true;
                        }
                        else
                        {
                            name = n;
                        }

                        break;
                    case "base":
                        if (!TryString(valueNode, out var b) || !SaneRef(b))
                        {
                            problems.Add($"{where}.base must be a plain branch name");
                            bad = true;
                        }
                        else
                        {
                            baseRef = b;
                        }

                        break;
                    case "workbench":
                        if (!TryString(valueNode, out var w) || !workbenchNames.Contains(w))
                        {
                            problems.Add($"{where}.workbench must name a workbench defined under workbenches");
                            bad = true;
                        }
                        else
                        {
                            workbench = w;
                        }

                        break;
                    case "trust":
                        if (TryString(valueNode, out var t) && t is "sandbox" or "owner")
                        {
                            trust = t == "owner" ? RepoTrust.Owner : RepoTrust.Sandbox;
                        }
                        else
                        {
                            problems.Add($"{where}.trust must be sandbox or owner");
                            bad = true;
                        }

                        break;
                    default:
                        problems.Add($"{where}: unknown key \"{Truncate(key)}\" (allowed: {string.Join(", ", RepoKeys)})");
                        bad = true;
                        break;
                }
            }

            if (!map.Children.ContainsKey(new YamlScalarNode("name")))
            {
                problems.Add($"{where}.name is required");
                continue;
            }

            if (bad || name is null)
            {
                continue;
            }

            if (!seen.Add(name))
            {
                problems.Add($"{where}: the repo {name} is listed twice");
                continue;
            }

            if (!map.Children.ContainsKey(new YamlScalarNode("workbench")) && !workbenchNames.Contains(workbench))
            {
                problems.Add($"{where}.workbench defaults to \"{workbench}\", which is not defined under workbenches; set it");
                continue;
            }

            repos.Add(new PollerRepo(name, baseRef, workbench, trust));
        }
    }

    private static Dictionary<string, string>? ReadCredentials(YamlNode node, List<string> problems)
    {
        if (node is YamlScalarNode { Value: null or "" })
        {
            return [];
        }

        if (node is not YamlMappingNode map)
        {
            problems.Add("credentials must be a mapping of NAME to a reference (env:NAME, file:/path, user-secrets:KEY)");
            return null;
        }

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (keyNode, valueNode) in map.Children)
        {
            var name = (keyNode as YamlScalarNode)?.Value ?? "?";
            if (!CredentialName().IsMatch(name))
            {
                problems.Add($"credentials: \"{Truncate(name)}\" is not a valid name (capital letters, digits and underscores)");
                continue;
            }

            string? error = null;
            CredentialReference? reference = null;
            if (!TryString(valueNode, out var text))
            {
                problems.Add($"credentials.{name} must be a reference string");
            }
            else if (!CredentialReference.TryParse(text, out reference, out error))
            {
                problems.Add($"credentials.{name}: {error}");
            }
            else
            {
                result[name] = reference!.ToString();
            }
        }

        return result;
    }

    private static Dictionary<string, WorkbenchProfile>? ReadWorkbenches(
        YamlNode node,
        Dictionary<string, string> credentials,
        List<string> problems)
    {
        if (node is not YamlMappingNode map || map.Children.Count == 0)
        {
            problems.Add("workbenches must be a mapping with at least one workbench");
            return null;
        }

        var result = new Dictionary<string, WorkbenchProfile>(StringComparer.Ordinal);
        foreach (var (keyNode, valueNode) in map.Children)
        {
            var name = (keyNode as YamlScalarNode)?.Value ?? "?";
            if (!WorkbenchName().IsMatch(name))
            {
                problems.Add($"workbenches: \"{Truncate(name)}\" is not a valid name (lowercase letters, digits and dashes)");
                continue;
            }

            var profile = ReadWorkbench(name, valueNode, credentials, problems);
            if (profile is not null)
            {
                result[name] = profile;
            }
        }

        return result;
    }

    private static WorkbenchProfile? ReadWorkbench(
        string name,
        YamlNode node,
        Dictionary<string, string> credentials,
        List<string> problems)
    {
        var where = $"workbenches.{name}";
        if (node is not YamlMappingNode map)
        {
            problems.Add($"{where} must be a mapping");
            return null;
        }

        var before = problems.Count;
        string? agent = null;
        string? auth = null;
        string? model = null;
        var creds = new List<string>();
        string? image = null;
        List<string>? command = null;
        long memory = 0;
        long workspace = 0;
        double cpus = 0;
        var pids = 0;
        var timeout = TimeSpan.Zero;
        var isInternal = false;
        var internalGiven = false;
        var noNetwork = false;

        foreach (var (keyNode, valueNode) in map.Children)
        {
            var key = (keyNode as YamlScalarNode)?.Value ?? "?";
            switch (key)
            {
                case "agent":
                    if (TryString(valueNode, out var a) && a is WorkbenchProfile.AgentClaudeCode or WorkbenchProfile.AgentNone)
                    {
                        agent = a;
                    }
                    else
                    {
                        problems.Add($"{where}.agent must be claude-code or none");
                    }

                    break;
                case "auth":
                    if (TryString(valueNode, out var au) && au is AuthModes.Subscription or AuthModes.ApiKey)
                    {
                        auth = au;
                    }
                    else
                    {
                        problems.Add($"{where}.auth must be subscription or api-key");
                    }

                    break;
                case "model":
                    // It becomes a command-line argument of the agent CLI, so it must not be able to read as an option.
                    if (TryString(valueNode, out var mo) && ModelName().IsMatch(mo))
                    {
                        model = mo;
                    }
                    else
                    {
                        problems.Add($"{where}.model must be a model name or alias, like claude-sonnet-5-5 or opus (or left out: the agent CLI then uses its own default)");
                    }

                    break;
                case "credentials":
                    ReadCredentialNames(where, valueNode, credentials, creds, problems);
                    break;
                case "image":
                    if (TryString(valueNode, out var img) && img.Length is > 0 and <= 300 && !img.Any(char.IsControl))
                    {
                        image = img;
                    }
                    else
                    {
                        problems.Add($"{where}.image must be an image reference (name@sha256:...)");
                    }

                    break;
                case "command":
                    if (valueNode is YamlSequenceNode { Children.Count: > 0 } seq
                        && seq.Children.All(c => c is YamlScalarNode { Value: { Length: > 0 } }))
                    {
                        command = [.. seq.Children.Cast<YamlScalarNode>().Select(c => c.Value!)];
                    }
                    else
                    {
                        problems.Add($"{where}.command must be a non-empty list of strings");
                    }

                    break;
                case "memory":
                    TrySizeInto(where, key, valueNode, ref memory, problems);
                    break;
                case "workspace":
                    TrySizeInto(where, key, valueNode, ref workspace, problems);
                    break;
                case "cpus":
                    if (TryString(valueNode, out var c)
                        && double.TryParse(c, NumberStyles.Float, CultureInfo.InvariantCulture, out var cp)
                        && cp is > 0 and <= 64)
                    {
                        cpus = cp;
                    }
                    else
                    {
                        problems.Add($"{where}.cpus must be a number above 0 and at most 64");
                    }

                    break;
                case "pids":
                    if (TryInt(valueNode, 1, 65536, out var p))
                    {
                        pids = p;
                    }
                    else
                    {
                        problems.Add($"{where}.pids must be a whole number from 1 to 65536");
                    }

                    break;
                case "timeout":
                    if (TryString(valueNode, out var d) && TryDuration(d, out var span))
                    {
                        timeout = span;
                    }
                    else
                    {
                        problems.Add($"{where}.timeout must be a duration like 90s, 20m or 336h");
                    }

                    break;
                case "internal":
                    if (valueNode is YamlScalarNode { Style: ScalarStyle.Plain, Value: "true" or "false" } flag)
                    {
                        isInternal = flag.Value == "true";
                        internalGiven = true;
                    }
                    else
                    {
                        problems.Add($"{where}.internal must be true or false");
                    }

                    break;
                case "network":
                    if (valueNode is YamlScalarNode { Style: ScalarStyle.Plain, Value: "none" })
                    {
                        noNetwork = true;
                    }
                    else
                    {
                        problems.Add($"{where}.network must be none (or left out: the workbench then gets its own network, see internal)");
                    }

                    break;
                default:
                    problems.Add($"{where}: unknown key \"{Truncate(key)}\" (allowed: {string.Join(", ", WorkbenchKeys)})");
                    break;
            }
        }

        foreach (var required in new[] { "agent", "image", "memory", "cpus", "pids", "workspace", "timeout" })
        {
            if (!map.Children.ContainsKey(new YamlScalarNode(required)))
            {
                problems.Add($"{where}.{required} is required");
            }
        }

        string? unusable = null;
        if (image is not null)
        {
            if (ImagePinned().IsMatch(image))
            {
                // Pinned by digest: nothing to add.
            }
            else if (image.Contains('<', StringComparison.Ordinal) && image.Contains('>', StringComparison.Ordinal))
            {
                unusable = "the image is a placeholder; build it and pin it by digest (name@sha256:...)";
            }
            else
            {
                problems.Add($"{where}.image must be pinned by digest (name@sha256:<64 hex digits>) and hold no spaces");
            }
        }

        ValidateAuth(where, agent, auth, creds, problems);
        if (agent == WorkbenchProfile.AgentNone && model is not null)
        {
            problems.Add($"{where}.model does not apply to agent: none");
        }

        if (noNetwork)
        {
            if (agent == WorkbenchProfile.AgentClaudeCode)
            {
                problems.Add($"{where}.network: none cannot be used with claude-code, which has to reach the model API");
            }

            if (internalGiven && !isInternal)
            {
                problems.Add($"{where}: network: none and internal: false contradict each other (no network at all means no route out)");
            }

            isInternal = true;
        }

        if (workspace > 0 && memory > 0 && workspace >= memory)
        {
            problems.Add($"{where}.workspace must be smaller than memory (the workspace is memory-backed)");
        }

        if (problems.Count > before || agent is null || image is null)
        {
            return null;
        }

        return new WorkbenchProfile(name, agent, auth, creds, image, command, memory, cpus, pids, workspace, timeout, isInternal, unusable, noNetwork, model);
    }

    private static void ValidateAuth(string where, string? agent, string? auth, List<string> creds, List<string> problems)
    {
        if (agent == WorkbenchProfile.AgentNone)
        {
            if (auth is not null)
            {
                problems.Add($"{where}.auth does not apply to agent: none");
            }

            return;
        }

        if (agent != WorkbenchProfile.AgentClaudeCode)
        {
            return;
        }

        if (auth is null)
        {
            problems.Add($"{where}.auth is required for claude-code (subscription or api-key)");
            return;
        }

        var needed = auth == AuthModes.ApiKey ? "ANTHROPIC_API_KEY" : "CLAUDE_CODE_OAUTH_TOKEN";
        var other = auth == AuthModes.ApiKey ? "CLAUDE_CODE_OAUTH_TOKEN" : "ANTHROPIC_API_KEY";
        if (!creds.Contains(needed))
        {
            problems.Add($"{where}: auth {auth} needs {needed} in credentials");
        }

        if (creds.Contains(other))
        {
            problems.Add($"{where}: auth {auth} must not also receive {other}, so a shift cannot bill the wrong account");
        }
    }

    private static void ReadCredentialNames(
        string where,
        YamlNode node,
        Dictionary<string, string> credentials,
        List<string> into,
        List<string> problems)
    {
        if (node is not YamlSequenceNode list)
        {
            problems.Add($"{where}.credentials must be a list of credential names");
            return;
        }

        foreach (var item in list.Children)
        {
            if (item is not YamlScalarNode { Value: { } credential })
            {
                problems.Add($"{where}.credentials entries must be names");
            }
            else if (PlatformConfig.ReservedCredentials.Contains(credential))
            {
                problems.Add($"{where}.credentials: {credential} belongs to the trusted services and is never passed to a workbench");
            }
            else if (!credentials.ContainsKey(credential))
            {
                problems.Add($"{where}.credentials: {Truncate(credential)} is not defined under credentials");
            }
            else if (into.Contains(credential))
            {
                problems.Add($"{where}.credentials: {credential} is listed twice");
            }
            else
            {
                into.Add(credential);
            }
        }
    }

    private static void TrySizeInto(string where, string key, YamlNode node, ref long target, List<string> problems)
    {
        if (TryString(node, out var text) && TrySize(text, out var bytes))
        {
            target = bytes;
        }
        else
        {
            problems.Add($"{where}.{key} must be a size in KiB, MiB or GiB, like 512MiB or 3GiB");
        }
    }

    /// <summary>Parses <c>64MiB</c>, <c>3GiB</c> or <c>512KiB</c>. Other units (MB, GB, bare numbers) are refused.</summary>
    public static bool TrySize(string text, out long bytes)
    {
        bytes = 0;
        var match = SizePattern().Match(text);
        if (!match.Success || !long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n == 0)
        {
            return false;
        }

        var factor = match.Groups[2].Value switch { "KiB" => 1L << 10, "MiB" => 1L << 20, _ => 1L << 30 };
        if (n > long.MaxValue / factor)
        {
            return false;
        }

        bytes = n * factor;
        return true;
    }

    /// <summary>Parses <c>90s</c>, <c>20m</c> or <c>336h</c>.</summary>
    public static bool TryDuration(string text, out TimeSpan span)
    {
        span = TimeSpan.Zero;
        var match = DurationPattern().Match(text);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n == 0)
        {
            return false;
        }

        span = match.Groups[2].Value switch
        {
            "s" => TimeSpan.FromSeconds(n),
            "m" => TimeSpan.FromMinutes(n),
            _ => TimeSpan.FromHours(n),
        };
        return span <= TimeSpan.FromDays(60);
    }

    private static bool TryString(YamlNode node, out string value)
    {
        value = string.Empty;
        if (node is not YamlScalarNode { Value: { } text })
        {
            return false;
        }

        value = text;
        return true;
    }

    private static bool TryInt(YamlNode node, int min, int max, out int value)
    {
        value = 0;
        return node is YamlScalarNode { Style: ScalarStyle.Plain, Value: { } text }
            && IntPattern().IsMatch(text)
            && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && value >= min
            && value <= max;
    }

    private static bool SaneRef(string text) =>
        text.Length is > 0 and <= 255
        && !text.StartsWith('-')
        && !text.StartsWith('/')
        && !text.EndsWith('/')
        && !text.EndsWith('.')
        && !text.Contains("..", StringComparison.Ordinal)
        && !text.Contains("//", StringComparison.Ordinal)
        && !text.Contains("@{", StringComparison.Ordinal)
        && !text.EndsWith(".lock", StringComparison.Ordinal)
        && text.All(c => !char.IsControl(c) && !char.IsWhiteSpace(c) && "~^:?*[\\".IndexOf(c, StringComparison.Ordinal) < 0);

    private static string Truncate(string text) => text.Length <= 64 ? text : text[..64];

    [GeneratedRegex("^[0-9]{1,10}\\z")]
    private static partial Regex IntPattern();

    [GeneratedRegex("^([0-9]{1,15})(KiB|MiB|GiB)\\z")]
    private static partial Regex SizePattern();

    [GeneratedRegex("^([0-9]{1,6})(s|m|h)\\z")]
    private static partial Regex DurationPattern();

    [GeneratedRegex(@"^(?!\.{1,2}/)[A-Za-z0-9_.-]{1,100}/(?!\.{1,2}\z)[A-Za-z0-9_.-]{1,100}\z")]
    private static partial Regex RepoName();

    [GeneratedRegex("^[A-Z][A-Z0-9_]{0,63}\\z")]
    private static partial Regex CredentialName();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._\[\]-]{0,99}\z")]
    private static partial Regex ModelName();

    [GeneratedRegex("^[a-z][a-z0-9-]{0,31}\\z")]
    private static partial Regex WorkbenchName();

    [GeneratedRegex("@sha256:[0-9a-f]{64}\\z")]
    private static partial Regex ImagePinned();
}
