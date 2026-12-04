using System.Text.RegularExpressions;
using Nightshift.Core.Git;

namespace Nightshift.Gatekeeper.Git;

/// <summary>
/// Runs git the way the Gatekeeper needs it: no system or user config, no prompts, no hooks, no
/// protocol except the one the remote uses, and the write token only through a credential helper
/// that reads an environment variable. The token is never in an argument or a URL, and it is
/// scrubbed from anything git prints.
/// </summary>
public sealed partial class SafeGit
{
    internal const string TokenVariable = "NIGHTSHIFT_GIT_TOKEN";

    private readonly string _hooksDirectory;
    private readonly string _emptyConfig;
    private readonly string? _token;
    private readonly TimeSpan _timeout;

    public SafeGit(GatekeeperOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var root = options.ResolveWorkRoot();
        _hooksDirectory = Path.Combine(root, ".empty-hooks");
        _emptyConfig = Path.Combine(root, ".empty-gitconfig");
        Directory.CreateDirectory(_hooksDirectory);
        File.WriteAllText(_emptyConfig, string.Empty);
        _token = string.IsNullOrEmpty(options.WriteToken) ? null : options.WriteToken;
        _timeout = TimeSpan.FromSeconds(Math.Max(1, options.GitTimeoutSeconds));
    }

    /// <summary>
    /// Runs <c>git</c>. <paramref name="remoteUrl"/> is the remote this command talks to, if any: its
    /// scheme (<c>file</c> or <c>https</c>) is the only protocol allowed. <paramref name="allowLocalFile"/>
    /// is for fetching from a bundle file the Gatekeeper wrote itself.
    /// </summary>
    public async Task<GitResult> RunAsync(
        string? workDir,
        IEnumerable<string> args,
        CancellationToken cancellationToken,
        string? remoteUrl = null,
        bool allowLocalFile = false)
    {
        var fullArgs = BuildArguments(args, remoteUrl, allowLocalFile);
        var env = BuildEnvironment(remoteUrl);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            var result = await GitRunner.RunAsync(workDir, fullArgs, env, timeout.Token);
            return result with { StdOut = Scrub(result.StdOut), StdErr = Scrub(result.StdErr) };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GatekeeperUnavailableException($"git {args.FirstOrDefault()} timed out after {_timeout.TotalSeconds:0} seconds");
        }
    }

    /// <summary>Runs git and returns trimmed stdout, or throws with git's (scrubbed) message.</summary>
    public async Task<string> RunOrThrowAsync(
        string? workDir,
        IEnumerable<string> args,
        CancellationToken cancellationToken,
        string? remoteUrl = null,
        bool allowLocalFile = false)
    {
        var list = args.ToList();
        var result = await RunAsync(workDir, list, cancellationToken, remoteUrl, allowLocalFile);
        if (!result.Succeeded)
        {
            var message = string.IsNullOrWhiteSpace(result.StdErr) ? result.StdOut : result.StdErr;
            throw new GatekeeperUnavailableException($"git {list.FirstOrDefault()} failed: {Shorten(message)}");
        }

        return result.StdOut.Trim();
    }

    /// <summary>Removes the write token and any password in a URL from text that may be shown or logged.</summary>
    public string Scrub(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var scrubbed = UrlCredentials().Replace(text, "${scheme}***@");
        return _token is null ? scrubbed : scrubbed.Replace(_token, "[redacted]", StringComparison.Ordinal);
    }

    public static string Shorten(string text, int max = 400)
    {
        var line = text.Trim();
        return line.Length <= max ? line : line[..max] + "...";
    }

    internal List<string> BuildArguments(IEnumerable<string> args, string? remoteUrl, bool allowLocalFile)
    {
        var scheme = remoteUrl is null ? null : SchemeOf(remoteUrl);
        var full = new List<string>
        {
            "-c", "core.hooksPath=" + _hooksDirectory,
            "-c", "protocol.allow=never",
            "-c", "transfer.fsckObjects=true",
            "-c", "fetch.fsckObjects=true",
            "-c", "fetch.recurseSubmodules=false",
            "-c", "submodule.recurse=false",
            "-c", "gc.auto=0",
            "-c", "credential.helper=",
        };
        if (allowLocalFile || scheme == "file")
        {
            full.AddRange(["-c", "protocol.file.allow=always"]);
        }

        if (scheme == "https")
        {
            full.AddRange(["-c", "protocol.https.allow=always"]);
            if (_token is not null)
            {
                // The helper reads the token from the environment at run time; it is not in this text.
                full.AddRange(["-c", "credential.helper=!f() { echo username=x-access-token; echo \"password=$" + TokenVariable + "\"; }; f"]);
            }
        }

        full.AddRange(args);
        return full;
    }

    internal Dictionary<string, string> BuildEnvironment(string? remoteUrl)
    {
        var env = new Dictionary<string, string>
        {
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_CONFIG_GLOBAL"] = _emptyConfig,
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GCM_INTERACTIVE"] = "never",
        };
        if (_token is not null && remoteUrl is not null && SchemeOf(remoteUrl) == "https")
        {
            env[TokenVariable] = _token;
        }

        return env;
    }

    private static string SchemeOf(string url)
    {
        if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            return "file";
        }

        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return "https";
        }

        throw new GatekeeperUnavailableException("the remote URL must be file:// or https://");
    }

    [GeneratedRegex(@"(?<scheme>[A-Za-z][A-Za-z0-9+.-]*://)[^/@\s]+@", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex UrlCredentials();
}
