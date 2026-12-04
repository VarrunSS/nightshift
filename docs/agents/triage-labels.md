# Triage labels

Skills talk about five triage roles. This file maps each role to the label string used in this
repo's tracker. When a skill mentions a role, use the label from the right-hand column.

| Role | Label in our tracker | Meaning |
|---|---|---|
| `needs-triage` | `needs-triage` | A maintainer needs to look at this issue |
| `needs-info` | `needs-info` | Waiting on the reporter for more information |
| `ready-for-agent` | `nightshift:ready` | Fully specified; Nightshift may pick it up |
| `ready-for-human` | `ready-for-human` | Needs a person to implement it |
| `wontfix` | `wontfix` | Will not be done |

## `nightshift:ready` is the trigger

This label starts work, so it is handled differently from the others:

- **Only a human applies it,** and only after reading the whole issue. An agent never labels an
  issue `nightshift:ready`, including one it just wrote.
- **It is a gate, not a hint.** The Dispatcher re-reads the issue when it claims the shift and
  skips it if the label is gone. It also skips it if the issue was edited after the label was
  added, so edit first and label last. If you change an issue after labelling it, remove the label
  and add it again.
- **Only allow-listed repos count.** The label on a repo that is not in `nightshift.yml` does
  nothing.
- **A ready issue is specified, not vague.** It says what to change, how to tell it is done, and
  which tests or checks should pass.
