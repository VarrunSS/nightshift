namespace Nightshift.Tests;

/// <summary>Where the repository's root is, found by walking up from the test binaries to <c>Nightshift.slnx</c>.</summary>
internal static class RepoPaths
{
    public static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Nightshift.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Nightshift.slnx was not found above " + AppContext.BaseDirectory);
    }
}
