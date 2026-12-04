# Inner-loop judges

**Status:** Idea · **Related:** [the rehearsal](../design.md#the-rehearsal)

- **Why:** the rehearsal only runs what the target repo already checks. A repo with weak hooks
  lets weak work through to the draft PR. A second opinion could catch work that passes the hooks
  but does not do what the issue asked.
- **Direction:** after the rehearsal passes, a **judge** checks that the work finished the issue,
  and a **reviewer** in a fresh session checks it against the issue's acceptance criteria. A
  failure goes back to the agent like a hook failure does, within the same attempt cap.
- **Open questions:** whether the judge is the same agent CLI or a different model; how not to
  double the cost of every shift; how to tell the judge is any good (it needs evals, which now exist:
  see below).
- **Not before:** there are enough eval cases to tune a judge against. Evals are built (slice 7,
  [Evals](../design.md#evals-slice-7)) but there is one case, only the fake agent has been through it, and
  the word *judge* there means something else: the eval judge scores a finished bundle with hidden tests
  after the fact, it does not check work while a shift runs. So this idea is not unblocked yet: it needs many
  more cases and real runs to show whether a second opinion would catch anything the hooks miss. Until then
  the human reviewing the draft PR is the judge.
