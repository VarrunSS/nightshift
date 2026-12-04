# slugify: stray hyphens, accented letters and slugs that do not fit our column

We store slugs in a `VARCHAR(40)` column and the blog has started to publish ugly URLs. Three things are wrong with `slugify` in `src/slugify.js`.

**1. Hyphens at the ends.** Punctuation at the start or end of a title leaves a hyphen behind:

```js
slugify("Hello, World!"); // "hello-world-"   (want "hello-world")
```

A slug must never start or end with a hyphen.

**2. Accented letters are thrown away.** `slugify("Crème Brûlée")` gives `cr-me-br-l-e`. Accented Latin letters should fold to their plain ASCII letter, so that title becomes `creme-brulee`. Anything else that is not a letter or digit still acts as a separator.

**3. No way to limit the length.** Add an optional second argument, `slugify(text, { maxLength })`:

- The result is never longer than `maxLength` characters.
- Cut at a word boundary when you can, so `slugify("the quick brown fox", { maxLength: 12 })` is `the-quick`, not `the-quick-bro`.
- If the first word alone is longer than `maxLength`, cut that word at `maxLength` characters.
- The result never ends with a hyphen, however it was cut.
- `maxLength` must be a positive whole number. Anything else (zero, a negative number, `2.5`, a string) throws a `RangeError`.
- Without `maxLength` nothing is truncated, as today.

If a title has no letters or digits at all (`"!!!"`, `"  "`), the slug is the empty string.

Please add tests for all of this to `test/slugify.test.js` and fix the example in the README.
