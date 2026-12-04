namespace Nightshift.Gatekeeper;

/// <summary>A scratch directory holding the Gatekeeper's own bare clone. Deleted on dispose.</summary>
internal sealed class VerifiedClone : IDisposable
{
    private VerifiedClone(string root)
    {
        Root = root;
        RepoPath = Path.Combine(root, "repo.git");
        BundlePath = Path.Combine(root, "shift.bundle");
    }

    public string Root { get; }

    public string RepoPath { get; }

    public string BundlePath { get; }

    public static VerifiedClone Create(string workRoot)
    {
        var root = Path.Combine(workRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return new VerifiedClone(root);
    }

    public void Dispose() => DeleteDirectory(Root);

    /// <summary>Deletes a directory tree, clearing read-only flags (git pack files are read-only on Windows).</summary>
    internal static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            catch (IOException)
            {
                // Deleting below reports the real problem.
            }
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // Scratch space only; a leftover folder is not worth failing a request over.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
