# Stop 2: Onboard with AI

About 10 minutes.

## What it is

- Onboarding here is a conversation. You can ask this session questions about Nightshift and get answers
  taken from the docs.
- Two kinds of answer exist. A question that matches an entry in `docs/project-tour/faq.md` gets that
  entry's text word for word, with its id. A question that does not match gets an answer built from the
  sections `docs/project-tour/index.md` points to, labelled **not canonical**, with an offer to add it to the
  FAQ (`docs/project-tour/README.md#the-same-answer-promise`).
- If the docs do not cover a question, the answer says so instead of guessing
  (`docs/project-tour/index.md#if-nothing-here-covers-it`).

## Look at this

- `docs/project-tour/faq.md`: the canonical answers, each with its sources.
- `docs/project-tour/index.md#i-want-to`: the map from a topic to the doc sections that cover it.
- `CONTEXT.md#language`: the words the answers use. Where a term has an "Avoid" line, the answers
  follow it (a **workbench** is the profile and a container is one instance of it;
  `docs/agents/domain.md#use-the-glossarys-vocabulary`).

## Why it matters

Two people who ask the same thing should not get two different answers about a trust boundary. Making
the important answers word-for-word identical, and labelling the rest, keeps that honest. The promise is
narrow on purpose: only FAQ answers are identical (`docs/project-tour/README.md#the-same-answer-promise`).

## Try it

Ask these in this session, in your own words. No commands to run.

- "Why is the Gatekeeper separate?" (`Q-TRUST-001`)
- "Who holds which credential?" (`Q-TRUST-002`)
- "What happens when a hook is not executable?" (`Q-AGENT-001`)

Then ask one of them a second way ("why can't the Dispatcher open the PR itself?") and check you get
the same id and the same text. Then ask something the FAQ does not cover, for example how the poller
backs off, and check the answer is marked not canonical and cites a section.

## Check yourself

- What does "not canonical" mean? `Q-DOCS-004`
- Which doc do I read for a topic? `Q-DOCS-001`

## End with

The next stop shows how the docs are organised. Say `next` or run `/project-tour 3`.
