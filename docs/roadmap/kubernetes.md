# Kubernetes

**Status:** Idea · **Related:** [ADR 0005](../adr/0005-host-mode-and-sandbox-mode.md)

- **Why:** a Docker workbench shares the Docker VM's kernel, which is acceptable for repos the
  owner trusts on one machine but is weaker isolation than a sandboxed runtime. Running on more
  than one machine also needs a scheduler.
- **Direction:** a second `ISandbox` backend that runs a workbench as a one-shot Kubernetes pod
  or job under the same hardening floor, perhaps with gVisor or Kata. Workbench profiles and the
  Dispatcher would not change; the backend would.
- **Open questions:** how the Dispatcher pulls output from a finished pod, as the Docker archive
  API does for a stopped container today; how the `gate` network is expressed; what runs the
  Postgres queue.
- **Not before:** the Docker backend works end to end (slice 4), so there is a real `ISandbox`
  to compare a second backend against.
