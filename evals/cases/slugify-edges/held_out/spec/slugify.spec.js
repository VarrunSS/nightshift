// Held-out tests for the slugify-edges case. The agent never sees this file: it is copied into the
// checkout by the judge after the agent has finished.
import assert from "node:assert/strict";
import { test } from "node:test";
import { slugify } from "../src/slugify.js";

test("keeps the old behaviour for plain titles", () => {
  assert.equal(slugify("Hello World"), "hello-world");
  assert.equal(slugify("Top 10 Tips"), "top-10-tips");
  assert.equal(slugify("a -- b   c", {}), "a-b-c");
});

test("never starts or ends with a hyphen", () => {
  assert.equal(slugify("Hello, World!"), "hello-world");
  assert.equal(slugify("  --Hello, World!--  "), "hello-world");
  assert.equal(slugify("(draft) Release notes"), "draft-release-notes");
});

test("folds accented letters to ASCII", () => {
  assert.equal(slugify("Crème Brûlée"), "creme-brulee");
  assert.equal(slugify("Åsa Ångström"), "asa-angstrom");
  assert.equal(slugify("Niño's café"), "nino-s-cafe");
});

test("returns an empty string when nothing is left", () => {
  assert.equal(slugify("!!!"), "");
  assert.equal(slugify("  "), "");
  assert.equal(slugify(""), "");
  assert.equal(slugify("***", { maxLength: 5 }), "");
});

test("maxLength cuts at a word boundary", () => {
  assert.equal(slugify("the quick brown fox", { maxLength: 12 }), "the-quick");
  assert.equal(slugify("the quick brown fox", { maxLength: 9 }), "the-quick");
  assert.equal(slugify("the quick brown fox", { maxLength: 15 }), "the-quick-brown");
  assert.equal(slugify("the quick brown fox", { maxLength: 100 }), "the-quick-brown-fox");
});

test("maxLength never leaves a trailing hyphen", () => {
  assert.equal(slugify("ab cd", { maxLength: 3 }), "ab");
  assert.equal(slugify("ab cd", { maxLength: 2 }), "ab");
  assert.equal(slugify("ab cd", { maxLength: 4 }), "ab");
});

test("a first word longer than maxLength is cut at maxLength", () => {
  assert.equal(slugify("extraordinary claims", { maxLength: 5 }), "extra");
  assert.equal(slugify("extraordinary", { maxLength: 1 }), "e");
});

test("maxLength must be a positive whole number", () => {
  for (const bad of [0, -3, 2.5, "10", NaN, Infinity, null]) {
    assert.throws(() => slugify("hello", { maxLength: bad }), RangeError, `maxLength ${String(bad)}`);
  }
});
