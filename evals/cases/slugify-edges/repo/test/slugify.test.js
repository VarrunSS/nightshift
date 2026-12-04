import assert from "node:assert/strict";
import { test } from "node:test";
import { slugify } from "../src/slugify.js";

test("lower-cases and joins words with hyphens", () => {
  assert.equal(slugify("Hello World"), "hello-world");
});

test("collapses runs of punctuation and spaces into one hyphen", () => {
  assert.equal(slugify("a -- b   c"), "a-b-c");
});

test("keeps digits", () => {
  assert.equal(slugify("Top 10 Tips"), "top-10-tips");
});
