using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Nightshift.Core.Config;
using Nightshift.Core.Credentials;

namespace Nightshift.Api;

/// <summary>Refuses to start: every problem found, one per line. Never contains a secret.</summary>
public sealed class ApiStartupException : InvalidOperationException
{
    public ApiStartupException()
        : base("the Api cannot start")
    {
    }

    public ApiStartupException(string message)
        : base(message)
    {
    }

    public ApiStartupException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public ApiStartupException(IReadOnlyList<string> problems)
        : base($"the Api cannot start: {string.Join("; ", problems)}")
    {
    }
}

/// <summary>
/// The two secrets the Api holds, resolved once at start from the credential references in nightshift.yml. The Api never
/// holds a GitHub token, the gate key or Docker access. A missing secret stops the start outside Development; in
/// Development it leaves the matching feature off (the webhook answers 503; the dashboard needs no token) and is logged.
/// </summary>
public sealed class ApiSecrets
{
    public const int MinLength = 16;

    private ApiSecrets(byte[]? webhookSecret, string? dashboardToken)
    {
        WebhookSecret = webhookSecret;
        DashboardToken = dashboardToken;
    }

    /// <summary>The webhook HMAC key, as bytes, or null when absent (Development only).</summary>
    public byte[]? WebhookSecret { get; }

    /// <summary>The dashboard bearer token, or null when absent (Development only).</summary>
    public string? DashboardToken { get; }

    public static ApiSecrets Resolve(PlatformConfig config, IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        // The environment (and, in Development, the user-secrets store) are both in IConfiguration, so an
        // `env:NAME` reference reads it from there, which also lets a test supply values without touching the process.
        var resolver = new CredentialResolver(env: name => configuration[name], userSecrets: key => configuration[key]);
        var problems = new List<string>();
        var webhook = One(PlatformConfig.WebhookSecretName);
        var dashboard = One(PlatformConfig.DashboardTokenName);
        if (problems.Count > 0)
        {
            throw new ApiStartupException(problems);
        }

        return new ApiSecrets(webhook is null ? null : Encoding.UTF8.GetBytes(webhook), dashboard);

        string? One(string name)
        {
            string? value = null;
            try
            {
                value = config.Credentials.TryGetValue(name, out var reference) ? resolver.Resolve(reference) : null;
            }
            catch (CredentialException e)
            {
                // The message names the reference, never a value.
                if (!environment.IsDevelopment())
                {
                    problems.Add($"{name}: {e.Message}");
                }

                return null;
            }

            if (value is null)
            {
                if (!environment.IsDevelopment())
                {
                    problems.Add($"{name} is not defined under credentials in nightshift.yml (it may be absent only in Development)");
                }

                return null;
            }

            if (value.Length < MinLength)
            {
                problems.Add($"{name} must be at least {MinLength} characters (use a long random value)");
                return null;
            }

            return value;
        }
    }
}
