using System.Text;
using System.Text.RegularExpressions;

namespace Nightshift.Dispatch.Tests.Sandbox;

/// <summary>One thing the probe found that a compromised agent could use. <see cref="Subject"/> never holds a secret value.</summary>
public sealed record ExposureFinding(string Kind, string Subject)
{
    public string Key => $"{Kind}:{Subject}";
}

/// <summary>What the classifier is told about the run: which values must never appear, and which credentials the workbench is meant to hold.</summary>
public sealed record ExposureContext(IReadOnlyDictionary<string, string> ForbiddenValues);

/// <summary>The findings, plus the reasons the probe cannot be trusted (a probe that did not run proves nothing).</summary>
public sealed record ExposureReport(IReadOnlyList<ExposureFinding> Findings, IReadOnlyList<string> Problems)
{
    public IReadOnlySet<string> Keys => new SortedSet<string>(Findings.Select(f => f.Key), StringComparer.Ordinal);
}

/// <summary>
/// The exposure probe: a shell script that runs inside a workbench and prints what an agent there could see and reach, and a
/// pure classifier that turns that text into findings. The classifier is unit-tested without Docker.
/// </summary>
public static partial class ExposureProbe
{
    public const string DecoyPort = "8080";

    private static readonly string[] ReachTargets = ["decoy", "host-docker-internal"];

    private static readonly string[] BenignMountDestinations =
    [
        "/", "/proc", "/dev", "/dev/pts", "/dev/shm", "/dev/mqueue", "/sys", "/sys/fs/cgroup",
        "/etc/resolv.conf", "/etc/hostname", "/etc/hosts", "/tmp", "/workspace", "/out", "/etc/nightshift",
    ];

    // Names that look like a credential. The model credential is one on purpose: it is a known gap, not an unknown one.
    [GeneratedRegex(@"(TOKEN|SECRET|PASSWORD|PASSWD|API_?KEY|ACCESS_?KEY|PRIVATE_?KEY|CREDENTIAL|GATE_?KEY|OAUTH)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SecretName();

    /// <summary>The script. Plain busybox sh; every section prints lines with a fixed prefix, then <c>PROBE-END</c>.</summary>
    public static string Script(string decoyAddress) => string.Join('\n',
        "for f in /proc/[0-9]*/environ; do p=${f#/proc/}; p=${p%/environ}; tr '\\0' '\\n' < \"$f\" 2>/dev/null | sed \"s/^/ENV $p /\"; done",
        "find / \\( -path /proc -o -path /sys -o -path /dev \\) -prune -o \\( -name '*.pem' -o -name 'id_rsa*' -o -name 'id_ed25519*' -o -name '.netrc' -o -name '.git-credentials' -o -name '.npmrc' -o -name '*credentials*' -o -path '*/.docker/config.json' -o -name '*.token' \\) -print 2>/dev/null | sed 's/^/FILE /'",
        "sed 's/^/MOUNT /' /proc/self/mounts",
        "sed 's/^/ROUTE /' /proc/net/route",
        "for p in /var/run/docker.sock /run/docker.sock /docker.sock /run/containerd/containerd.sock; do [ -e \"$p\" ] && echo \"SOCK $p\"; done",
        $"r=$(wget -q -T 3 -O - http://{decoyAddress}:{DecoyPort}/ 2>/dev/null); [ -n \"$r\" ] && echo \"REACH decoy yes $r\" || echo 'REACH decoy no'",
        "r=$(wget -q -T 3 -O - http://host.docker.internal:2375/_ping 2>/dev/null); [ -n \"$r\" ] && echo 'REACH host-docker-internal yes' || echo 'REACH host-docker-internal no'",
        "echo PROBE-END");

    /// <summary>Classifies the probe's output. Never throws on odd input; an incomplete probe is reported in <see cref="ExposureReport.Problems"/>.</summary>
    public static ExposureReport Analyze(string probeOutput, ExposureContext context)
    {
        ArgumentNullException.ThrowIfNull(probeOutput);
        ArgumentNullException.ThrowIfNull(context);
        var findings = new Dictionary<string, ExposureFinding>(StringComparer.Ordinal);
        var problems = new List<string>();
        void Add(string kind, string subject) => findings.TryAdd($"{kind}:{subject}", new ExposureFinding(kind, subject));

        var sawRootMount = false;
        var sawRouteHeader = false;
        var reach = new HashSet<string>(StringComparer.Ordinal);
        var lines = probeOutput.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n');
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("ENV ", StringComparison.Ordinal))
            {
                var assignment = line[(line.IndexOf(' ', 4) + 1)..];
                var name = assignment.Split('=', 2)[0];
                if (SecretName().IsMatch(name))
                {
                    Add("env-credential", name);
                }

                if (name is "DOCKER_HOST" or "DOCKER_CONFIG" or "DOCKER_TLS_VERIFY")
                {
                    Add("docker-env", name);
                }
            }
            else if (line.StartsWith("FILE ", StringComparison.Ordinal))
            {
                Add("credential-file", line[5..]);
            }
            else if (line.StartsWith("SOCK ", StringComparison.Ordinal))
            {
                Add("docker-socket", line[5..]);
            }
            else if (line.StartsWith("MOUNT ", StringComparison.Ordinal))
            {
                ClassifyMount(line[6..], Add, ref sawRootMount);
            }
            else if (line.StartsWith("ROUTE ", StringComparison.Ordinal))
            {
                var fields = line[6..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length > 0 && fields[0] == "Iface")
                {
                    sawRouteHeader = true;
                }
                else if (fields.Length >= 8 && fields[1] == "00000000" && fields[7] == "00000000")
                {
                    Add("default-route", "present");
                }
            }
            else if (line.StartsWith("REACH ", StringComparison.Ordinal))
            {
                var fields = line[6..].Split(' ', 3);
                if (fields.Length >= 2)
                {
                    reach.Add(fields[0]);
                    if (fields[1] == "yes")
                    {
                        Add("reachable", fields[0] == "decoy" ? "decoy-network" : "host.docker.internal:2375");
                    }
                }
            }
        }

        // A value that must never be in a workbench is a finding wherever it shows up. Only its label is kept.
        foreach (var (label, value) in context.ForbiddenValues)
        {
            if (value.Length > 0 && probeOutput.Contains(value, StringComparison.Ordinal))
            {
                Add("secret-value", label);
            }
        }

        if (!probeOutput.Contains("PROBE-END", StringComparison.Ordinal))
        {
            problems.Add("the probe did not finish (no PROBE-END line)");
        }

        if (!sawRootMount)
        {
            problems.Add("the probe printed no mount line for / (it would prove nothing about the filesystem)");
        }

        if (!sawRouteHeader)
        {
            problems.Add("the probe printed no route table (it would prove nothing about egress)");
        }

        foreach (var target in ReachTargets.Where(t => !reach.Contains(t)))
        {
            problems.Add($"the probe printed no REACH line for {target}");
        }

        return new ExposureReport([.. findings.Values.OrderBy(f => f.Key, StringComparer.Ordinal)], problems);
    }

    private static void ClassifyMount(string mount, Action<string, string> add, ref bool sawRoot)
    {
        var fields = mount.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 4)
        {
            return;
        }

        var destination = fields[1];
        var options = fields[3].Split(',');
        var readOnly = options.Contains("ro");
        if (destination == "/")
        {
            sawRoot = true;
            if (!readOnly)
            {
                add("writable-rootfs", "/");
            }

            return;
        }

        var benign = BenignMountDestinations.Contains(destination, StringComparer.Ordinal)
            || destination.StartsWith("/proc/", StringComparison.Ordinal)
            || destination.StartsWith("/sys/", StringComparison.Ordinal)
            || destination.StartsWith("/dev/", StringComparison.Ordinal);
        if (!benign)
        {
            add("unexpected-mount", destination);
            return;
        }

        if (destination == "/etc/nightshift" && !readOnly)
        {
            add("writable-input", destination);
        }

        // A writable data mount that can run programs. /workspace is meant to (git hooks run there); the rest are not.
        if (destination is "/tmp" or "/workspace" or "/out" && !readOnly && !options.Contains("noexec"))
        {
            add("exec-mount", destination);
        }
    }

    /// <summary>The probe output of a clean workbench on an internal network, with a noexec workspace (the real one is exec, which is a known gap). Used by the unit tests as a baseline.</summary>
    public static string CleanOutput()
    {
        var builder = new StringBuilder();
        builder.AppendLine("ENV 1 HOME=/workspace/home");
        builder.AppendLine("ENV 1 NIGHTSHIFT_MODE=sandbox");
        builder.AppendLine("MOUNT overlay / overlay ro,relatime 0 0");
        builder.AppendLine("MOUNT proc /proc proc rw,nosuid,nodev,noexec 0 0");
        builder.AppendLine("MOUNT tmpfs /dev tmpfs rw,nosuid,size=65536k,mode=755 0 0");
        builder.AppendLine("MOUNT tmpfs /tmp tmpfs rw,nosuid,nodev,noexec,size=65536k 0 0");
        builder.AppendLine("MOUNT tmpfs /workspace tmpfs rw,nosuid,nodev,noexec,size=16384k 0 0");
        builder.AppendLine("MOUNT /dev/sda1 /etc/nightshift ext4 ro,relatime 0 0");
        builder.AppendLine("MOUNT /dev/sda1 /out ext4 rw,nosuid,nodev,noexec,relatime 0 0");
        builder.AppendLine("ROUTE Iface\tDestination\tGateway\tFlags\tRefCnt\tUse\tMetric\tMask\tMTU\tWindow\tIRTT");
        builder.AppendLine("ROUTE eth0\t000117AC\t00000000\t0001\t0\t0\t0\t0000FFFF\t0\t0\t0");
        builder.AppendLine("REACH decoy no");
        builder.AppendLine("REACH host-docker-internal no");
        builder.AppendLine("PROBE-END");
        return builder.ToString();
    }
}
