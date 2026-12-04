using Nightshift.Core;

namespace Nightshift.Dispatcher.Cloning;

/// <summary>A bare clone on disk, the commit it is at and the repo contract read from that commit. Dispose to delete it.</summary>
public sealed class ClonedRepo : IDisposable
{
    private readonly string _root;

    public ClonedRepo(string root, string path, string baseSha, RepoContract contract)
    {
        _root = root;
        Path = path;
        BaseSha = baseSha;
        Contract = contract;
    }

    /// <summary>The bare repository directory (no working tree).</summary>
    public string Path { get; }

    /// <summary>The full commit id the base ref pointed at when it was cloned.</summary>
    public string BaseSha { get; }

    /// <summary>Parsed from <c>.nightshift.yml</c> at <see cref="BaseSha"/>. Nothing from the repo is ever run.</summary>
    public RepoContract Contract { get; }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                // Git marks pack files read-only, which blocks deletion on Windows.
                foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(_root, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A leftover temp directory is not worth failing a shift for.
        }
    }
}

/// <summary>The clone failed. The message has the token scrubbed out.</summary>
public sealed class CloneException : Exception
{
    public CloneException()
    {
    }

    public CloneException(string message)
        : base(message)
    {
    }

    public CloneException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public interface ICloner
{
    /// <exception cref="CloneException">The clone failed.</exception>
    /// <exception cref="RepoContractException">The repo's contract is missing or invalid.</exception>
    Task<ClonedRepo> CloneAsync(string repo, string baseRef, CancellationToken cancellationToken);
}
