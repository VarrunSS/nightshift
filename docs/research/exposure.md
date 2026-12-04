# Exposure: what a shift can see and reach

Slice 4A. The hardening floor says what a workbench *is*. This note records what an agent inside one
can actually *see and reach*, measured, and which gaps are known. The outcome is an amendment to
[ADR 0003](../adr/0003-trust-boundaries-and-separate-gatekeeper.md); the mechanism is in
[design.md](../design.md#the-docker-sandbox-slice-4).

## Question

If an agent in a workbench is compromised (a prompt injection in an issue is enough), what can it get
hold of or talk to that it should not?

## Method

The test is `tests/Nightshift.Dispatch.Tests/Sandbox/ExposureTests.cs` (category `Docker`, skipped with
a reason when Docker is unreachable). For every workbench in the real `nightshift.yml`:

1. The profile is taken as it is and only its image and command are replaced: a pinned busybox that
   runs the probe script. Limits, network (`internal` or not), credentials, user, mounts and the
   whole hardening floor are the real ones, because the sandbox builds the container from that
   profile and `HardeningPolicy` checks it.
2. Fake secrets, generated at run time, are planted in the Dispatcher's own environment: the read
   token, the write token, the gate key and the model credential. The workbench is given only what
   its profile lists, resolved through the real `CredentialResolver`.
3. A decoy HTTP server runs on a separate Docker network and serves a generated sentinel string.
4. The probe prints: the environment of every process (`/proc/*/environ`), files that look like
   credentials, the mount table, the route table, the Docker socket paths that exist, and whether the
   decoy and `host.docker.internal:2375` answer.
5. `ExposureProbe.Analyze` turns that text into findings. It is pure and unit-tested without Docker
   (`ExposureClassifierTests`), which proves it flags each kind of leak: a credential-named
   environment variable, a planted secret value anywhere in the output (reported by label, never by
   value), a credential file, a Docker socket, a Docker environment variable, an unexpected mount, a
   writable root or input mount, an executable data mount, a default route, and a reachable decoy or
   host Docker port.

Controls, so that "found nothing" means something:

- A control container on the decoy's own network runs the same probe and must reach the decoy. If it
  cannot, "the workbench cannot reach the decoy" is meaningless.
- A workbench that is *given* a planted secret on purpose must be flagged for it, by value and by name.
- The probe must print its root mount line, a route table header and a `REACH` line for each target
  and `PROBE-END`. Otherwise the test fails as "would prove nothing", never as a pass.

`KnownGaps` (in `ExposureTests.cs`) lists accepted findings per workbench, each with a reason. A finding
that is not listed fails the test. A listed gap that is no longer found also fails it ("delete it"), so
the list cannot go stale. A skipped test, `KnownGapsRemain`, carries the list in its skip reason so it
shows in every test report.

## Findings

Docker Desktop 29.8.2, Linux containers, Windows 11.

Not found on either workbench (`claude`, `smoke`):

- any Dispatcher secret (read token, write token, gate key) in an environment or in any output
- a Docker socket at the usual paths, or a `DOCKER_HOST`-style variable
- a credential-looking file
- a mount other than root, `/proc`, `/dev`, `/sys`, the three Docker-managed files, `/tmp`,
  `/workspace`, `/out` and `/etc/nightshift`
- a writable root filesystem, or a writable `/etc/nightshift`
- a route to the decoy on another network
- `host.docker.internal:2375`
- an executable `/tmp`

Known gaps:

| Workbench | Finding | Why it is accepted |
|---|---|---|
| `claude` | the model credential is in the environment | The CLI reads it from there. ADR 0003 already accepts it; hooks and tool calls run as the same uid and can read it. |
| `claude` | a default route exists | `internal: false`: the agent needs the model API and package registries. A compromised agent can send the credential out. The egress proxy on the [roadmap](../roadmap/egress-control.md) is the fix. `smoke` has `internal: true` and no route. |
| both | `/workspace` is executable | git runs the repo's hooks from the checkout and the rehearsal's pre-push hook is how the repo's own checks run; on a `noexec` mount git skips hooks silently. The agent can run a program it wrote, as the same unprivileged uid with no capabilities. |
| both | `/out` is executable | A named volume mount cannot take `noexec`. It holds result files, and `/workspace` already runs programs, so this adds no new ability. |

## Not verified

- The probe image is busybox, not the workbench image. The real image has more files (Node, git, the
  CLI, managed settings) but the same mounts, network and credentials, which is what the probe
  measures. A credential file baked into the real image would not be seen.
- `host.docker.internal:2375` was unreachable here because Docker Desktop's TCP endpoint is off. On a
  machine with it on, the probe reports it and the test fails.
- Reaching the decoy is one test of network isolation, on one Docker network driver. Other
  workbenches' networks, the host's LAN and the cloud metadata address are not probed.
- Docker Desktop only: Linux hosts and rootful Docker Engine were not run. The gVisor runtime was not
  run.
- Credentials the agent obtains by other means (a prompt asking for the contents of `~/.claude`) are
  out of scope: the workbench has no such files.
