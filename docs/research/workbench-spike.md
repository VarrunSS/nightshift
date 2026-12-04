# Workbench spike (slice 1b)

Date: 2026-12-04. Host: Windows 11, Docker Desktop 29.8.2 (Linux containers), Git Bash, Node 24.
Question: can the Claude Code CLI and the agent host run inside a container that meets the hardening
floor from ADR 0003 and ADR 0005? No credential was used. Nothing was run against the model API, no
token was passed into a container, and every run used `--network none`.

The image is local only: `nightshift-workbench:spike`, image id
`sha256:e0364fce56bb310fae42a8199a57efd943f4cc4acab90a50187980c9f0dd68e9`. It is built from
`node:24-bookworm-slim@sha256:f3690d9da7fcdea20facb2f14f08cbd0f6e442164d8b4bae44f11e850597b48f`
(the index digest, resolved with `docker buildx imagetools inspect node:24-bookworm-slim`).

Files: `images/workbench/Dockerfile`, `images/workbench/managed-settings.json`,
`images/workbench/Dockerfile.dockerignore`. Build from the repository root:

```
npm --prefix agent-host run build
docker build -f images/workbench/Dockerfile -t nightshift-workbench:spike .
```

Every run below used this floor (`floor.sh`, with the extra arguments after it):

```
docker run --rm --read-only --user 20001:20001 --cap-drop ALL --security-opt no-new-privileges \
  --tmpfs /tmp:rw,noexec,nosuid,nodev,size=64m \
  --tmpfs /workspace:rw,nosuid,nodev,size=512m,uid=20001,gid=20001 \
  -e HOME=/workspace/home --memory 1g --memory-swap 1g --cpus 1 --pids-limit 256 --network none ...
```

Exception: question 7 only works when `/workspace` also has `exec` (see the findings). Those runs say so.

## 1. Can the image be built?

**Yes.** Three stages, about 45 s cold.

- `claude`: `npm install -g @anthropic-ai/claude-code@2.1.333`. The npm route works for 2.1.333: the
  package is a small wrapper whose postinstall links the platform binary (`claude-code-linux-x64`,
  a 414 MB native executable) to `bin/claude.exe`. Only `/usr/local/lib/node_modules/@anthropic-ai`
  is copied into the final image; npm and its cache stay behind.
- `policy`: renders the session settings from the compiled `dist/guard/settings.js` with the hook
  path `/opt/nightshift/agent-host/dist/guard/guard-hook.js` and fails the build if the committed
  `managed-settings.json` differs from that rendering, so the image cannot drift from
  `agent-host/src/guard/settings.ts`.
- Runtime: `git`, `bash`, `ca-certificates` via apt with `--no-install-recommends`; user and group
  `20001` (`workbench`, shell `/usr/sbin/nologin`, no home directory); `dist/` and `package.json`
  root-owned under `/opt/nightshift/agent-host`; the entrypoint is
  `node /opt/nightshift/agent-host/dist/main.js`. `dist/` has no runtime dependencies (the package has
  only devDependencies), so no `node_modules` is copied.

`allowManagedHooksOnly: true` is included. The key is not in `claude --help`, but it is present in the
installed 2.1.333 binary and read from managed settings:

```
$ grep -a -o '[^"]\{0,20\}allowManagedHooksOnly[^"]\{0,60\}' claude.exe | head
...FNa(){return _di(v())?.settings?.allowManagedHooksOnly===!0}...
...hooks modules are turned off here (disableAllHooks, allowManagedHooksOnly or a policy)...
```

`--help` documents the intent in its `--bare` text ("Admin-managed (policy) settings and the hooks of
managed plugins still apply"). The key is accepted without a schema warning. Whether it blocks hooks
from other sources is Not verified (needs a session that runs tools).

One build bug found and fixed: `COPY --chmod=0644 file /etc/claude-code/file` also applied 0644 to the
directory COPY created, so `/etc/claude-code` had no execute bit and the file was unreadable for
uid 20001. The Dockerfile now creates the directory (0755) first.

## 2. Does `claude --version` run under the floor?

**Yes.** Exit 0, 0.5 to 0.6 s (the first run after the build, and a second one).

```
$ floor.sh --entrypoint claude nightshift-workbench:spike --version
2.1.333 (Claude Code)          real 0m0.618s
```

`--version` writes nothing: a `find /workspace /tmp -newer` after it lists nothing, and `/workspace/home`
is not even created.

A real run (`claude -p`, next question) writes only under `HOME` and `/tmp`:

```
/workspace/home/.claude.json
/workspace/home/.claude/{plugins/store/*.json, projects/-workspace/<session>.jsonl,
                         projects/-workspace/memory/, sessions/, backups/.claude.json.backup.*}
/tmp/cc-socks/                     (messaging socket)
/tmp/claude-20001/fswatch-probe-*  (file-watch probe)
```

- `HOME` does not have to exist: the CLI creates `/workspace/home` itself. The agent host should create
  it anyway with mode 0700.
- No XDG directory was touched (`~/.config`, `~/.cache`, `~/.local` stay absent).
- Nothing outside `/tmp` and `/workspace` needed to be writable. The image's own `/etc/claude-code`,
  `/opt` and `/usr` are only read.
- `claude auth status` reports `configDirectory: /workspace/home/.claude`. So transcripts that Claude
  keeps under `~/.claude/projects` live in tmpfs and disappear with the container; the host's own
  stream-json transcript is the only durable one.

## 3. Does `claude -p` without credentials fail fast and cleanly?

**Yes.** About 1 s, exit 1, no hang, no network attempt needed. Plain text:

```
$ echo hi | timeout 60 claude -p
Not logged in · Please run /login          exit=1   elapsed=1s
```

With the adapter's flags (`--output-format stream-json --verbose --setting-sources user
--strict-mcp-config --settings <file> --permission-mode bypassPermissions`) the failure is in-band, which
the adapter must recognise. A `system/init` event is emitted, then a synthetic assistant message with
`"error":"authentication_failed"`, then the result event:

```
{"type":"assistant", ... "model":"<synthetic>", "content":[{"type":"text","text":"Not logged in · Please run /login"}], "error":"authentication_failed","is_api_error_message":true}
{"type":"result","subtype":"success","is_error":true,"terminal_reason":"api_error","api_error_status":null,"total_cost_usd":0,"duration_ms":170,"result":"Not logged in · Please run /login"}
exit=1
```

Note `subtype` is `"success"` even though `is_error` is true, so the adapter must test `is_error` and
`terminal_reason`, not the subtype. Total wall time through `docker run` was 1.04 s.

`claude doctor` runs non-interactively with stdin closed, exits cleanly:

```
Running: npm-global (2.1.333)
Managed settings (remote): not fetched — no usable credentials for the settings fetch
API connectivity
- API (api.anthropic.com): failed after 1 ms: Can't reach the API server ... (EAI_AGAIN)
...
No installation issues found.
```

`claude auth status` prints JSON (`"loggedIn": false`) and exits 1.

## 4. Is the managed-settings file picked up?

**The file is read and recognised as policy; enforcement is Not verified.** Without credentials the CLI
still validates the settings, and every run prints this for each `Write(...)` deny rule, naming the
source as managed policy settings:

```
Permission deny rule (managed policy settings): Write(**/.claude/settings*.json) is not matched by file
permission checks — only Edit(path) rules are. Use Edit(**/.claude/settings*.json) instead (Edit rules
cover all file-editing tools).
```

`claude doctor` repeats the same four warnings under "Permission rules that may not work as written".
The rules come only from that file, so this is evidence that
`/etc/claude-code/managed-settings.json` is loaded and labelled as the managed source (a run without the file was not tried). It does not show
that the deny rules block a tool call or that the PreToolUse hook fires; that needs a session that runs
tools (see Not verified).

## 5. Does the guard hook run as uid 20001?

**Yes.**

```
uid=20001(workbench) gid=20001(workbench) groups=20001(workbench)
$ echo '{"tool_name":"Bash","tool_input":{"command":"git commit -n -m x"}}' | node /opt/nightshift/agent-host/dist/guard/guard-hook.js
Nightshift guard: blocked (git commit -n (--no-verify)). The repository's git hooks and its policy files must stay as they are. ...
exit=2
$ ... "command":"git status" ...                      exit=0
$ echo 'not json' | node .../guard-hook.js            "blocked, the hook input is not valid JSON"   exit=2
```

## 6. Can uid 20001 modify the policy or the hook?

**No, and each of two layers is enough alone.** With the full floor (read-only root):

```
echo x >> /etc/claude-code/managed-settings.json   Permission denied
rm   /etc/claude-code/managed-settings.json        Read-only file system
mv   /etc/claude-code/managed-settings.json /tmp/x Read-only file system
chmod 666 /etc/claude-code/managed-settings.json   Read-only file system
echo x > /opt/nightshift/agent-host/dist/guard/guard-hook.js   Read-only file system
touch /opt/nightshift/new                          Read-only file system
mkdir /etc/claude-code/managed-settings.d          Read-only file system
touch /usr/local/bin/x, touch /rootfile            Read-only file system
mount -o remount,rw /                              must be superuser to use mount
```

Without `--read-only` (file ownership alone, all other flags kept) every one of these also fails:
`append: Permission denied`, `rm: Permission denied`, `chmod: Operation not permitted`,
`hook overwrite: Permission denied`, `new file in /etc/claude-code: Permission denied`. The hash of the
file was unchanged afterwards.

## 7. Does git work as uid 20001, and does the rehearsal run?

**Yes, but only if `/workspace` is mounted with `exec`.** This is the main finding of the spike.

First attempt, with the floor exactly as specified (no `exec` on `/workspace`): git init, config and
commit work, a bare repository in `/tmp` works, and a bundle verifies. But the pre-push hook did not run,
and the push still succeeded:

```
hint: The '.git/hooks/pre-push' hook was ignored because it's not set as executable.
push exit=0                      <- even for a hook that does `exit 1`
{"ok":true,"output":"hint: The '.git/hooks/pre-push' hook was ignored ..."}   <- rehearsePush()
```

Cause: Docker adds `noexec` to every tmpfs mount unless `exec` is given. The task's `/workspace` option
list had no `exec`, and the mount table confirms it:

```
/tmp        rw,nosuid,nodev,noexec,relatime
/workspace  rw,nosuid,nodev,noexec,relatime
```

With `exec,nosuid,nodev,size=512m,uid=20001,gid=20001` on `/workspace` (and `/tmp` unchanged, still
noexec):

```
/workspace  rw,nosuid,nodev,relatime
pre-push hook ran (pass)                 push exit=0
pre-push hook ran (FAIL)                 error: failed to push some refs ...   push exit=1
{"ok":false,"output":"pre-push hook ran (FAIL)\nerror: failed to push some refs to '/tmp/nightshift-rehearsal-UPPoC6'\n","timedOut":false}   <- rehearsePush()
{"ok":true,"output":"ok-now\n","timedOut":false}
```

- The sink bare repository in `/tmp` needs no exec permission: git only writes objects and refs there,
  and it has no hooks. A script placed in `/tmp` does fail (`Permission denied`, exit 126), which is the
  intent of noexec there.
- Git needed nothing else in `/tmp`; it left only the sink directory.
- The agent host's `rehearsePush` (`os.tmpdir()` is `/tmp`) works unchanged.
- `git config --global` works because `HOME=/workspace/home` is on tmpfs.
- Hooks that call node, npm or other tools from the repo (husky, lefthook) run only if `/workspace`
  is exec; build tools in the repo's `setup` step need it too.

## 8. Image size and cold start

- Image: 726 MB of filesystem (`du -xsh /`); Docker Desktop reports `Size` 1.07 GB for the local image
  (the image store's figure, not explained here). Of the 726 MB: the base about 220 MB, apt packages
  (git) 102 MB, the Claude binary 414 MB.
- `claude --version` cold (first run after the build): 0.62 s through `docker run`; warm 0.50 s.
- `claude -p` with no credentials: about 1.0 s end to end.

## Findings that change the design

1. **Mount `/workspace` with `exec`.** Without it the rehearsal silently passes: git ignores
   non-executable hooks with only a hint, exit 0. `HardeningPolicy` must require `exec` on the
   workspace tmpfs and still require `noexec` on `/tmp`; ADR 0005 and the design's hardening list
   should say so. The mutation table test needs a case for a missing `exec`.
2. **Make the rehearsal fail closed on that hint.** Treat `was ignored because it's not set as
   executable` in the push output as a failure (or run a preflight that executes a trivial hook), so a
   mount mistake cannot turn into "the repo's checks passed".
3. **Drop the `Write(...)` deny rules from `agent-host/src/guard/settings.ts`.** The CLI says only
   `Edit(path)` rules are matched by file permission checks and that Edit rules cover all file-editing
   tools. The four `Write(...)` entries do nothing and print four warnings on every run and in
   `claude doctor`. The Dockerfile's drift check compares against the rendering, so change both
   together (update `images/workbench/managed-settings.json` after changing `settings.ts`).
4. **The adapter must treat in-band errors.** With no or bad credentials the CLI exits 1 with a stream-json
   result whose `subtype` is `"success"` but `is_error` is `true` and `terminal_reason` is `api_error`.
   Key off `is_error` and the assistant message's `error` field (`authentication_failed`).
5. **The CLI's own transcripts live in tmpfs.** `~/.claude/projects/...jsonl` vanishes with the
   container. If the Dispatcher wants the transcript, the agent host's saved stream-json output must
   be written to the output area it exports.
6. **The sandbox needs no host-visible state for Claude.** It writes only `HOME` and `/tmp/claude-<uid>`,
   `/tmp/cc-socks`. The tmpfs sizes used here (64 MB for `/tmp`, 512 MB for `/workspace`) were enough
   for a start, an auth failure and git work; real runs and big clones will need a larger `/workspace`
   size, which is a sizing decision for slice 4.
7. **Image size.** The native binary is 414 MB. The base image still carries npm, yarn and corepack
   (not needed at run time); removing them would save a little. Not done in the spike.
8. **Set `DISABLE_AUTOUPDATER=1`** (done in the image). `claude doctor` reports auto-updates disabled by
   that variable; the root filesystem is read-only so an update could not apply anyway.
9. **`--bare` skips settings hooks.** `--help` says `--bare` skips hooks "defined in settings". The
   agent cannot pass flags to the host's CLI invocation, but the adapter must never add `--bare`; if
   the guard hook is the control, it only holds while the adapter's flag list stays as it is.

## Not verified

- Anything needing a real token: an actual agent run, tool execution inside the container (the Bash tool
  and its shell snapshot with `/tmp` noexec), and the CLI under `bypassPermissions`.
- Enforcement of managed settings: that the deny rules block `git commit -n` through the CLI, that the
  PreToolUse hook fires under `bypassPermissions`, and that `allowManagedHooksOnly: true` leaves the
  managed hook running while blocking hooks from other sources. The hook script itself was tested
  directly (question 5); the file was shown to be loaded (question 4).
- That project settings (`.claude/settings.json` in the repo) are ignored with `--setting-sources user`
  while managed settings still apply.
- Rate-limit events and their text, and the reset-time parse in the adapter.
- Behaviour with a network: TLS to the API with `ca-certificates`, the workbench's own network, proxies.
- Real-size workloads: memory and CPU limits under a real agent run, and the tmpfs sizes.
- That `exec` on `/workspace` is acceptable for the threat model. It lets the agent run binaries it
  writes there; the controls are `no-new-privileges`, no capabilities, no network route to the
  Gatekeeper and the non-root uid. No exposure test was run.
- Other architectures: only linux-x64 was built; arm64 and musl are untested.
- `strace`-level proof that nothing else writes: the check was a `find -newer` after a run, which
  covers files created or changed, not attempted writes that failed.
