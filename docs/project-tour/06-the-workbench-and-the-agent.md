# Stop 6: The workbench and the agent

About 20 minutes. Harness deep dive.

## What it is

- **The workbench** is a named profile for the sandbox a shift runs in: image, user, limits, network and the
  credential names it may receive. It comes only from `nightshift.yml` (`CONTEXT.md#language`). The Docker
  sandbox creates one container per shift from it (`docs/design.md#the-docker-sandbox-slice-4`).
- **The hardening floor** is checked by `HardeningPolicy` on the final create request and once per workbench
  at start, and it reports every violation, not the first. It requires, among other things, an image pinned by
  digest, a numeric non-root uid, all capabilities dropped, a read-only root, volumes only, no published ports,
  and memory, CPU and pids limits (`docs/design.md#the-docker-sandbox-slice-4`).
- **`/workspace` is `exec`, on purpose.** git runs a repo's hooks from the checkout, and the rehearsal's
  pre-push hook is how the platform runs the repo's own checks. The cost is that an agent can write a program
  into `/workspace` and run it, as the same unprivileged uid. `/tmp` stays `noexec`
  (`docs/design.md#the-docker-sandbox-slice-4`).
- **Input is uploaded, never bind-mounted,** and the Dispatcher never gets the raw Docker socket: a filtering
  proxy allows only the calls the backend makes (`docs/design.md#the-docker-proxy-policy`).
- **Exposure is measured.** The exposure test found no Dispatcher secret, Docker socket or extra mount in any
  workbench, and lists the gaps that are known and accepted (`docs/design.md#exposure-results`,
  `docs/research/exposure.md#findings`).
- **The agent host** is the TypeScript process inside the workbench. It builds the fenced prompt, drives the
  agent adapter, commits what is left over and runs the rehearsal. It holds the model credential and no GitHub
  credential (`CONTEXT.md#language`).
- **The credential check** runs before anything else and fails closed: for example `ANTHROPIC_API_KEY` set
  under a `subscription` profile, or a base-URL variable, makes it refuse to start
  (`docs/design.md#credentials`).
- **The guard hook** blocks habits such as `--no-verify`. It is a guard against habit and prompt injection,
  not a boundary (`docs/design.md#the-guard-hook`).
- **The rehearsal** pushes to a throwaway local bare repo so the repo's own pre-push hook runs. A repo with
  no such hook has its `check` command run instead. A failure goes back to the agent, up to three times. A
  hook git cannot execute fails closed (`docs/design.md#the-rehearsal`).
- **The time limit** is passed to the agent host, which stops a minute before the workbench is killed and
  saves the work so far (`docs/design.md#what-runs-today-host-mode-slice-1`).
- **Host mode and sandbox mode** differ in where the agent runs and which credential it holds. The agent host
  is the same in both (`docs/adr/0005-host-mode-and-sandbox-mode.md#decision`).

## Look at this

Docs first: `docs/design.md#the-docker-sandbox-slice-4`, `docs/design.md#the-rehearsal`,
`docs/design.md#host-mode-and-sandbox-mode`, `docs/adr/0004-pluggable-agent-adapters-and-credential-references.md#decision`
and `docs/research/exposure.md#findings`.

Then in code:

- `src/Nightshift.Sandbox/Docker/HardeningPolicy.cs` and `src/Nightshift.Sandbox/Docker/DockerSandbox.cs`.
- `agent-host/src/main.ts` (the shift), `agent-host/src/credentials.ts` (the credential check) and
  `agent-host/src/rehearsal.ts` (the rehearsal and `hookWasIgnored`).
- `agent-host/src/guard/guard-hook.ts`: the guard hook.
- `images/workbench/`: the workbench image.

## Why it matters

The agent is the least trusted party, and it is given a place where being wrong is cheap. The floor is the
reason an agent that is fooled by an issue still cannot reach GitHub or the host. The one deliberate hole,
`/workspace` being `exec`, is written down with its cost instead of hidden
(`docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#amended-2026-12-04-slice-4a-the-docker-backend`).
The sandbox has run only on Docker Desktop with a fake agent: the real `claude` inside the real image is
unchecked (`docs/design.md#not-verified`).

## Try it

```sh
dotnet test tests/Nightshift.Dispatch.Tests --filter "FullyQualifiedName~HardeningPolicyTests"
```

No Docker needed: it takes a good create request, breaks the floor one way at a time and checks each break
is reported. Then read the list of mutations at the top of
`tests/Nightshift.Dispatch.Tests/Sandbox/HardeningPolicyTests.cs` against the floor in
`docs/design.md#the-docker-sandbox-slice-4`.

## Check yourself

- Why is `/workspace` mounted `exec`? `Q-SANDBOX-001`
- What does the hardening floor require? `Q-SANDBOX-002`
- Why a proxy in front of the Docker socket? `Q-SANDBOX-003`
- What happens when a hook is not executable? `Q-AGENT-001`
- How does host mode differ from sandbox mode? `Q-AGENT-003`
- Is the guard hook a security boundary? `Q-AGENT-004`

## End with

Next, the service that opens the pull request. Say `next` or run `/project-tour 7`.
