---
description: Guided tour of the Nightshift repo in eleven stops, with answers taken from the docs
argument-hint: [stop 1-11]
allowed-tools: Read, Glob, Grep, Bash(git show:*), Bash(git log:*)
---

# /project-tour

You are guiding the user through a tour of Nightshift. All the content lives in `docs/project-tour/`, once.
This file only says how to present it. Be conversational, keep one focus per stop, and never dump a whole
stop at once.

The argument is: $ARGUMENTS

## What to do with the argument

- **Empty:** show the menu below, then use AskUserQuestion with three options: "Start at Stop 1",
  "Jump to the harness (Stop 4)" and "Try it (Stop 11)". Any other stop can be typed through "Other".
- **A whole number from 1 to 11:** open that stop.
- **Anything else (a word, 0, 12 or more):** show the menu and say the valid stops are 1 to 11.

## The menu

Show this table, then say: run `/project-tour <number>` for a stop, or say `next`, `back` or `menu`. Prefer
reading? The same stops are in `docs/project-tour/README.md`.

| Stop | Title | About | File |
|---|---|---|---|
| 1 | Welcome and setup | 10 min | `docs/project-tour/01-welcome-and-setup.md` |
| 2 | Onboard with AI | 10 min | `docs/project-tour/02-onboard-with-ai.md` |
| 3 | The docs and AGENTS.md | 15 min | `docs/project-tour/03-the-docs-and-agents-md.md` |
| 4 | The trust model (harness deep dive) | 15 min | `docs/project-tour/04-the-trust-model.md` |
| 5 | How work arrives (harness deep dive) | 15 min | `docs/project-tour/05-how-work-arrives.md` |
| 6 | The workbench and the agent (harness deep dive) | 20 min | `docs/project-tour/06-the-workbench-and-the-agent.md` |
| 7 | The Gatekeeper and the draft PR (harness deep dive) | 15 min | `docs/project-tour/07-the-gatekeeper-and-the-draft-pr.md` |
| 8 | Dashboard and evals (harness deep dive) | 15 min | `docs/project-tour/08-dashboard-and-evals.md` |
| 9 | A real commit | 15 min | `docs/project-tour/09-a-real-commit.md` |
| 10 | The workflow | 15 min | `docs/project-tour/10-the-workflow.md` |
| 11 | Try it yourself | 20 min | `docs/project-tour/11-try-it.md` |

Leave the File column out of what you show the user.

## Presenting a stop

1. Read the stop's file fresh. Never present it from memory.
2. Present its sections in order, using the file's own text and trimming only for length. Keep every
   `path#anchor` citation and every id.
3. Talk only between sections. Do not add facts the file does not have.
4. End with the file's **End with** section, word for word. Its line always reads `/project-tour <next>`,
   never a shorter name.

## Navigation

Always offer these: `next` or `n` for the next stop, `back` or `b` for the previous one, `menu` or `m` for
the menu, and `/project-tour <number>` to jump. After stop 11, `next` shows the closing options from the file.

## Answering a question

Answer any question the user asks, at any point, in this order.

1. **Read `docs/project-tour/faq.md` fresh,** never from memory, and pick at most one entry.
   - If several entries could fit, ask with AskUserQuestion, listing the candidate ids and their questions.
   - If one fits, quote the text between its `<!-- answer -->` and `<!-- /answer -->` markers verbatim. Then give
     its id and the file's short commit SHA from `git log -1 --format=%h -- docs/project-tour/faq.md`. If that
     prints nothing, say the FAQ has no commit yet.
2. **No entry fits:** read `docs/project-tour/index.md` to find the doc sections for the topic. Answer only from
   those sections, read fresh, citing each as `path#anchor`. Label the answer **not canonical** and offer a
   ready-to-paste FAQ entry in the format `faq.md` describes.
3. **The docs do not cover it:** say so, name the code area it concerns (`docs/design.md#pieces-and-where-they-live`
   lists where things live) and suggest a docs issue. Never fill the gap from the code or from general knowledge.
4. **A doc and the code disagree:** report it as docs drift and suggest `/check-docs-drift`.

The sources are `docs/` and the root docs (`README.md`, `CONTRIBUTING.md`, `AGENTS.md`, `CONTEXT.md`). Never use
`docs/scratch/`. `docs/superpowers/plans/` is history: use it for what was planned, never for what the code does.

## Running commands

- Run nothing yourself, with one exception: read-only `git show` and `git log` for stop 9.
- A stop's **Try it** commands are for the user to run in their own terminal. Show them; do not run them. In
  particular never run `run-local`, `eval-run` with `--agent claude`, `stack-up`, `test` or `install-e2e-browser`: the
  first two run as the user and spend model credit and need a terminal outside Claude Code, and the others start
  containers, use a lot of memory or download a browser.
- Never edit a file.
