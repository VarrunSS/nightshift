using Microsoft.Extensions.Configuration;

namespace Nightshift.Dispatcher;

/// <summary>Reads <c>user-secrets:KEY</c> references from the .NET user-secrets store (development only).</summary>
public static class UserSecretsLookup
{
    /// <summary>A lookup for the store of the Dispatcher project (its fixed UserSecretsId).</summary>
    public static Func<string, string?> Create()
    {
        var configuration = new ConfigurationBuilder().AddUserSecrets<DispatcherOptions>(optional: true).Build();
        return key => configuration[key];
    }
}
