# Working in slugkit

- Code is ES modules in `src/`. Use only Node's built-ins; this repo has no dependencies and no
  `npm install` step.
- Tests live in `test/` and use `node:test`. Run them with `npm test`. Add a test for every change.
- The pre-push hook runs the tests. Do not skip it.
- Keep `README.md` examples true.
