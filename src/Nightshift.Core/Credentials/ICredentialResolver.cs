using System.Text;

namespace Nightshift.Core.Credentials;

/// <summary>Turns a reference into the secret it points to. Never logs or throws a value.</summary>
public interface ICredentialResolver
{
    /// <exception cref="CredentialException">The reference cannot be resolved; the message names the reference only.</exception>
    string Resolve(string reference);
}

/// <summary>A reference that could not be resolved. The message names the reference, never a value.</summary>
public sealed class CredentialException : Exception
{
    public CredentialException()
    {
    }

    public CredentialException(string message)
        : base(message)
    {
    }

    public CredentialException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Resolves <c>env:</c>, <c>file:</c> and <c>user-secrets:</c> references.</summary>
public sealed class CredentialResolver : ICredentialResolver
{
    public const long MaxFileBytes = 64 * 1024;

    private readonly Func<string, string?> _env;
    private readonly Func<string, string?>? _userSecrets;

    public CredentialResolver(Func<string, string?>? env = null, Func<string, string?>? userSecrets = null)
    {
        _env = env ?? Environment.GetEnvironmentVariable;
        _userSecrets = userSecrets;
    }

    public string Resolve(string reference)
    {
        if (!CredentialReference.TryParse(reference, out var parsed, out var error) || parsed is null)
        {
            // The text may be a pasted secret, so it is not repeated.
            throw new CredentialException($"credential reference is invalid: {error}");
        }

        var shown = parsed.ToString();
        string? value;
        switch (parsed.Scheme)
        {
            case CredentialReference.Env:
                value = _env(parsed.Target);
                if (value is null)
                {
                    throw new CredentialException($"credential {shown}: the environment variable is not set");
                }

                break;
            case CredentialReference.UserSecrets:
                if (_userSecrets is null)
                {
                    throw new CredentialException($"credential {shown}: no user-secrets store is available here");
                }

                value = _userSecrets(parsed.Target);
                if (value is null)
                {
                    throw new CredentialException($"credential {shown}: the user-secrets key is not set");
                }

                break;
            default:
                value = ReadFile(parsed.Target, shown);
                break;
        }

        if (value.Length == 0)
        {
            throw new CredentialException($"credential {shown}: the value is empty");
        }

        return value;
    }

    private static string ReadFile(string path, string shown)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                throw new CredentialException($"credential {shown}: the file does not exist");
            }

            if (info.Length > MaxFileBytes)
            {
                throw new CredentialException($"credential {shown}: the file is larger than 64 KiB");
            }

            var text = File.ReadAllText(path, Encoding.UTF8);
            if (text.EndsWith("\r\n", StringComparison.Ordinal))
            {
                return text[..^2];
            }

            return text.EndsWith('\n') ? text[..^1] : text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new CredentialException($"credential {shown}: the file could not be read ({e.GetType().Name})", e);
        }
    }
}
