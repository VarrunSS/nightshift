using System.Formats.Tar;

namespace Nightshift.Sandbox.Docker;

/// <summary>
/// Builds the tar archives that are uploaded into a workbench's volumes (Docker's archive API, so no host path is ever
/// bind-mounted). Only regular files and directories go in: a link, device or socket in the Dispatcher's clone is
/// skipped, never followed. Everything is owned by the workbench user and is not group or world writable.
/// </summary>
public static class InputArchive
{
    public const int WorkbenchId = 20001;

    private const UnixFileMode PlainFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode ExecutableFileMode = PlainFileMode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
    private const UnixFileMode DirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    /// <summary>
    /// The archive for the input volume: <c>input.json</c> and the bare clone under <c>repo.git/</c>.
    /// A <c>hooks</c> directory in the clone is left out: nothing executable from the outside is wanted in the workbench,
    /// and the agent host clones with an empty template.
    /// </summary>
    public static async Task WriteInputAsync(Stream destination, ReadOnlyMemory<byte> inputJson, string bareRepoPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(bareRepoPath);
        await using var writer = new TarWriter(destination, TarEntryFormat.Pax, leaveOpen: true);
        await writer.WriteEntryAsync(FileEntry("input.json", inputJson.ToArray(), PlainFileMode), cancellationToken);
        await writer.WriteEntryAsync(DirectoryEntry(RepoDirectory()), cancellationToken);
        await AddDirectoryAsync(writer, new DirectoryInfo(bareRepoPath), RepoDirectory(), isRoot: true, cancellationToken);
    }

    /// <summary>
    /// The archive for the output volume: one directory entry, <c>out</c>, owned by the workbench user, so the agent host can
    /// write there whatever the image holds at that path. It is uploaded at <c>/</c> of the loader: an entry named <c>.</c>
    /// in an upload to the volume's own path is skipped by Docker, but an upload at the parent chowns the mount point.
    /// </summary>
    public static async Task WriteOutputRootAsync(Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        await using var writer = new TarWriter(destination, TarEntryFormat.Pax, leaveOpen: true);
        await writer.WriteEntryAsync(DirectoryEntry("out"), cancellationToken);
    }

    private static string RepoDirectory() => WorkbenchContainer.RepoDirectoryName;

    private static async Task AddDirectoryAsync(TarWriter writer, DirectoryInfo directory, string entryPath, bool isRoot, CancellationToken cancellationToken)
    {
        foreach (var info in directory.EnumerateFileSystemInfos().OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null)
            {
                continue;
            }

            var name = $"{entryPath}/{info.Name}";
            if (info is DirectoryInfo child)
            {
                if (isRoot && string.Equals(info.Name, "hooks", StringComparison.Ordinal))
                {
                    continue;
                }

                await writer.WriteEntryAsync(DirectoryEntry(name), cancellationToken);
                await AddDirectoryAsync(writer, child, name, isRoot: false, cancellationToken);
            }
            else if (info is FileInfo file)
            {
                var mode = !OperatingSystem.IsWindows() && file.UnixFileMode.HasFlag(UnixFileMode.UserExecute) ? ExecutableFileMode : PlainFileMode;
                var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    Mode = mode,
                    Uid = WorkbenchId,
                    Gid = WorkbenchId,
                    ModificationTime = file.LastWriteTimeUtc,
                    DataStream = new FileStream(file.FullName, System.IO.FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true),
                };
                try
                {
                    await writer.WriteEntryAsync(entry, cancellationToken);
                }
                finally
                {
                    await entry.DataStream.DisposeAsync();
                }
            }
        }
    }

    private static PaxTarEntry FileEntry(string name, byte[] content, UnixFileMode mode) => new(TarEntryType.RegularFile, name)
    {
        Mode = mode,
        Uid = WorkbenchId,
        Gid = WorkbenchId,
        ModificationTime = DateTimeOffset.UtcNow,
        DataStream = new MemoryStream(content, writable: false),
    };

    private static PaxTarEntry DirectoryEntry(string name) => new(TarEntryType.Directory, name)
    {
        Mode = DirMode,
        Uid = WorkbenchId,
        Gid = WorkbenchId,
        ModificationTime = DateTimeOffset.UtcNow,
    };
}
