# Egress control

**Status:** Idea · **Related:** [ADR 0003](../adr/0003-trust-boundaries-and-separate-gatekeeper.md)

- **Why:** a workbench holds the model token and has open outbound network access, because the
  agent must reach the model API and the repo's package registries. A compromised agent can send
  the token anywhere. ADR 0003 accepts this gap; this theme is how it could close.
- **Direction:** put the workbench on an internal-only Docker network with one proxy container that
  allows named hostnames (the model API, the package registries a repo needs) and nothing else. The
  proxy does not intercept TLS and holds no secrets.
- **Open questions:** which hosts a typical repo needs and where the list lives (the platform's
  `nightshift.yml` or the repo contract); whether an internal network plus a proxy behaves the same
  on Docker Desktop for Windows as on Linux; what happens to repos that need an arbitrary host.
- **Until then:** rotate the token, trust only owner-approved issues, scrub transcripts.
