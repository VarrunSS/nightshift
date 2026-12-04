using Nightshift.Core.Config;

namespace Nightshift.Sandbox.Docker;

/// <summary>
/// The start-up check: builds the create request a shift on each usable workbench would send, from a sample, and runs it
/// through <see cref="HardeningPolicy"/>. A profile that cannot produce a request that holds the floor (a limit set to 0,
/// an unpinned image) stops the process at start-up instead of failing its first shift.
/// </summary>
public static class HardeningProbe
{
    public const string SampleShift = "probe";

    /// <summary>Every problem found, as <c>workbench: problem</c>. Empty means every usable workbench passes.</summary>
    public static IReadOnlyList<string> Check(PlatformConfig config, string user = HardeningPolicy.DefaultUser)
    {
        ArgumentNullException.ThrowIfNull(config);
        var problems = new List<string>();
        foreach (var workbench in config.Workbenches.Values.Where(w => w.Usable))
        {
            var request = Sample(workbench);
            var names = WorkbenchNames.For(request.ShiftId, request.Attempt, workbench.Name);
            problems.AddRange(HardeningPolicy.Validate(WorkbenchContainer.Create(request, names, user)).Select(p => $"{workbench.Name}: {p}"));
            problems.AddRange(HardeningPolicy.ValidateLoader(WorkbenchContainer.CreateLoader(request, names)).Select(p => $"{workbench.Name} (loader): {p}"));
            if (!workbench.NoNetwork)
            {
                problems.AddRange(HardeningPolicy.ValidateNetwork(WorkbenchContainer.CreateNetwork(workbench)).Select(p => $"{workbench.Name} (network): {p}"));
            }

            problems.AddRange(HardeningPolicy.ValidateVolume(WorkbenchContainer.CreateVolume(names.InputVolume, request.ShiftId, request.Attempt, workbench.Name)).Select(p => $"{workbench.Name} (volume): {p}"));
        }

        return problems;
    }

    /// <summary>A sample request: the workbench's own credential names with placeholder values, an empty input.</summary>
    public static SandboxRequest Sample(WorkbenchProfile workbench)
    {
        ArgumentNullException.ThrowIfNull(workbench);
        var credentials = workbench.Credentials.ToDictionary(c => c, _ => "probe-placeholder", StringComparer.Ordinal);
        return new SandboxRequest(SampleShift, 1, workbench, ReadOnlyMemory<byte>.Empty, new SandboxCheckout(Path.GetTempPath(), new string('0', 40)), credentials, workbench.Timeout);
    }
}
