using System.Text.RegularExpressions;
using Nightshift.Core;
using Nightshift.Core.Credentials;
using Nightshift.Core.Git;

namespace Nightshift.Dispatcher.Cloning;

/// <summary>
/// Clones a repo for a shift without ever checking anything out or running anything from it
/// (trust review: "safe clone"). A bare, shallow, single-branch clone with hooks off, config files
/// off and prompts off; the token travels in the environment of the git process through a credential
/// helper, never in an argument or a URL, and the remote URL stored in the clone is token-free.
/// </summary>
public sealed partial class GitCloner : ICloner
{
    public const string DefaultBaseUrl = "https://github.com/";
    public const int Depth = 50;
    private const string TokenVariable = "NIGHTSHIFT_CLONE_TOKEN";

    private readonly string _baseUrl;
    private readonly string _workRoot;
    private readonly Func<string?>? _token;

    /// <param name="baseUrl">Where repos live: <c>https://github.com/</c> (default) or a <c>file://</c> directory in tests.</param>
    /// <param name="workRoot">A directory for the temporary clones (default: the system temp directory).</param>
    /// <param name="token">Supplies the read token when it is needed; null for public or local repos.</param>
    public GitCloner(string? baseUrl = null, string? workRoot = null, Func<string?>? token = null)
    {
        var url = baseUrl ?? DefaultBaseUrl;
        _baseUrl = url.EndsWith('/') ? url : url + "/";
        _workRoot = workRoot ?? Path.Combine(Path.GetTempPath(), "nightshift-clones");
        _token = token;
    }

    public async Task<ClonedRepo> CloneAsync(string repo, string baseRef, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(baseRef);
        if (!RepoName().IsMatch(repo))
        {
            throw new CloneException("the repo must look like owner/name");
        }

        if (!SaneRef(baseRef))
        {
            throw new CloneException("the base ref is not a plain branch name");
        }

        Directory.CreateDirectory(_workRoot);
        var root = Path.Combine(_workRoot, $"clone-{Guid.NewGuid():N}");
        var hooks = Path.Combine(root, "no-hooks");
        var templates = Path.Combine(root, "no-templates");
        var globalConfig = Path.Combine(root, "empty-gitconfig");
        var target = Path.Combine(root, "repo.git");
        Directory.CreateDirectory(hooks);
        Directory.CreateDirectory(templates);
        await File.WriteAllTextAsync(globalConfig, string.Empty, cancellationToken);

        var token = _token?.Invoke();
        var scrubber = token is null ? SecretScrubber.Empty : new SecretScrubber([token]);
        var env = new Dictionary<string, string>
        {
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_CONFIG_GLOBAL"] = globalConfig,
            ["GIT_TERMINAL_PROMPT"] = "0",
        };

        var args = new List<string> { "-c", $"core.hooksPath={hooks}" };
        if (token is not null)
        {
            env[TokenVariable] = token;
            // The helper reads the token from the environment: it is not in this argument.
            args.AddRange(["-c", "credential.helper=", "-c", $"credential.helper=!f() {{ echo username=x-access-token; echo password=${TokenVariable}; }}; f"]);
        }

        args.AddRange(
        [
            "clone", "--bare", "--no-recurse-submodules", "--depth", Depth.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--single-branch", "--branch", baseRef, $"--template={templates}", "--", $"{_baseUrl}{repo}.git", target,
        ]);

        try
        {
            var clone = await GitRunner.RunAsync(null, args, env, cancellationToken);
            if (!clone.Succeeded)
            {
                throw new CloneException($"git clone failed: {Shorten(scrubber.Scrub(clone.StdErr))}");
            }

            var sha = (await GitRunner.RunAsync(target, ["rev-parse", "--verify", $"refs/heads/{baseRef}^{{commit}}"], env, cancellationToken)).StdOut.Trim();
            if (!Sha().IsMatch(sha))
            {
                throw new CloneException($"the branch {baseRef} did not resolve to a commit");
            }

            var contract = await RepoContract.ReadFromBaseAsync(target, sha, cancellationToken);
            return new ClonedRepo(root, target, sha, contract);
        }
        catch
        {
            new ClonedRepo(root, target, string.Empty, new RepoContract(new Dictionary<string, string>(), [], [], RepoContract.DefaultMaxCommits)).Dispose();
            throw;
        }
    }

    private static string Shorten(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= 500 ? trimmed : trimmed[..500];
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

    [GeneratedRegex(@"^(?!\.{1,2}/)[A-Za-z0-9_.-]{1,100}/(?!\.{1,2}\z)[A-Za-z0-9_.-]{1,100}\z")]
    private static partial Regex RepoName();

    [GeneratedRegex("^[0-9a-f]{40}\\z")]
    private static partial Regex Sha();
}
