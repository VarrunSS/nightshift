namespace Nightshift.Dispatcher;

/// <summary>Settings of the Dispatcher process, bound from the <c>Dispatcher</c> configuration section.</summary>
public sealed class DispatcherOptions
{
    public const string Section = "Dispatcher";

    public const string SandboxDocker = "docker";
    public const string SandboxFake = "fake";

    /// <summary>
    /// The sandbox backend: <c>docker</c> (the default) runs each shift in a hardened container; <c>fake</c> runs a scripted
    /// stand-in and is accepted only in the <c>Testing</c> environment, so a real install can never run without a sandbox.
    /// </summary>
    public string Sandbox { get; set; } = SandboxDocker;

    /// <summary>How often leftover containers and volumes of crashed runs are removed.</summary>
    public TimeSpan SandboxReapInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The platform config (<c>nightshift.yml</c>).</summary>
    public string ConfigPath { get; set; } = "nightshift.yml";

    /// <summary>
    /// Where scrubbed transcripts are kept, as files (a transcript can reach 50 MiB, which does not belong in a
    /// database row; the <c>shift_events</c> row records the path). Default: a <c>nightshift</c> folder in the user's local app data.
    /// </summary>
    public string DataDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "nightshift");

    public string GatekeeperUrl { get; set; } = "http://127.0.0.1:7171/";

    /// <summary>Where repos are cloned from. <c>https://github.com/</c> unless a test points it at a local directory.</summary>
    public string GitBaseUrl { get; set; } = "https://github.com/";

    /// <summary>Names this process in <c>claimed_by</c>. Default: machine, process id and a random suffix.</summary>
    public string? DispatcherId { get; set; }

    public string ReadyLabel { get; set; } = "nightshift:ready";

    /// <summary>How long an idle claim loop waits before asking the queue again.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How often a running shift renews its 90 s lease.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(20);

    public TimeSpan ReapInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>A shift whose lease expires this many times (rate-limited attempts excluded) is failed.</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>How many times a publish is tried when the Gatekeeper is unreachable or answers 5xx.</summary>
    public int GateAttempts { get; set; } = 3;

    public TimeSpan GateRetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long to pause an account whose rate limit gave no usable reset time.</summary>
    public TimeSpan DefaultRateLimitPause { get; set; } = TimeSpan.FromMinutes(30);
}
