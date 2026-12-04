# Inner-loop judges

**Status:** Idea · **Related:** [the rehearsal](../design.md#the-rehearsal)

- **Why:** the rehearsal only runs what the target repo already checks. A repo with weak hooks
  lets weak work through to the draft PR. A second opinion could catch work that passes the hooks
  but does not do what the issue asked.
- **Direction:** after the rehearsal passes, a **judge** checks that the work finished the issue,
  and a **reviewer** in a fresh session checks it against the issue's acceptance criteria. A
  failure goes back to the agent like a hook failure does, within the same attempt cap.
- **Open questions:** whether the judge is the same agent CLI or a different model; how not to
  double the cost of every shift; how to tell the judge is any good (needs evals, slice 7).
- **Not before:** evals exist to tune the judge. Until then the human reviewing the draft PR is
  the judge.
