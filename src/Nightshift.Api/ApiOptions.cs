using Nightshift.Queue;

namespace Nightshift.Api;

/// <summary>Settings of the Api, bound from the <c>Api</c> configuration section.</summary>
public sealed class ApiOptions
{
    public const string Section = "Api";
    public const int DefaultDashboardPort = 8080;
    public const int DefaultWebhookPort = 8081;

    /// <summary>The webhook body cap: GitHub's own payload limit is 25 MB, but an <c>issues</c> event is a few KiB.</summary>
    public const int DefaultMaxWebhookBodyBytes = 1024 * 1024;

    /// <summary>
    /// The address both listeners bind. The loopback default keeps the dashboard off the network; the container sets
    /// <c>0.0.0.0</c> (inside its own network namespace) and compose publishes each port on the host's 127.0.0.1 only.
    /// </summary>
    public string BindAddress { get; set; } = "127.0.0.1";

    /// <summary>The dashboard listener: REST for the dashboard, behind the Host check and the token (slice 6 adds the pages).</summary>
    public int DashboardPort { get; set; } = DefaultDashboardPort;

    /// <summary>The webhook listener: the only one that may be tunnelled to the internet. It serves <c>POST /webhook/github</c> and nothing else.</summary>
    public int WebhookPort { get; set; } = DefaultWebhookPort;

    /// <summary>The platform config (<c>nightshift.yml</c>): the repo allow-list, workbenches and credential references.</summary>
    public string ConfigPath { get; set; } = "nightshift.yml";

    /// <summary>
    /// The <c>Host</c> header values (with port) the dashboard accepts, against DNS rebinding. Empty means
    /// <c>127.0.0.1:&lt;DashboardPort&gt;</c> and <c>localhost:&lt;DashboardPort&gt;</c>.
    /// </summary>
    public List<string> DashboardAllowedHosts { get; set; } = [];

    public int MaxWebhookBodyBytes { get; set; } = DefaultMaxWebhookBodyBytes;

    /// <summary>How long delivery ids are remembered.</summary>
    public TimeSpan DeliveryRetention { get; set; } = WebhookDeliveries.Retention;

    public IReadOnlyList<string> EffectiveDashboardHosts() =>
        DashboardAllowedHosts.Count > 0
            ? DashboardAllowedHosts
            : [$"127.0.0.1:{DashboardPort}", $"localhost:{DashboardPort}"];
}
