import { describe, expect, it } from "vitest";
import { InputError, isSaneRef, parseInput, validateInput } from "../src/input.js";

const GOOD = {
  shift_id: "local-20261204-120000-abc123",
  repo: "my-repo",
  base_ref: "main",
  base_sha: "0123456789abcdef0123456789abcdef01234567",
  issue: { number: 0, title: "A title", body: "A body" },
  commands: { setup: "npm ci", check: "npm test", extra: "anything" },
  adapter: "claude-code",
  auth: "host-login",
  max_rehearsals: 3,
};

const clone = (): Record<string, unknown> => JSON.parse(JSON.stringify(GOOD)) as Record<string, unknown>;
const with_ = (patch: (o: Record<string, unknown>) => void): unknown => {
  const o = clone();
  patch(o);
  return o;
};

const BAD: Array<[string, unknown, RegExp]> = [
  ["a non-object", [], /must be a JSON object/],
  ["an unknown top-level key", with_((o) => { o["extra"] = 1; }), /unknown key "extra"/],
  ["an unknown issue key", with_((o) => { (o["issue"] as Record<string, unknown>)["labels"] = []; }), /unknown key "labels"/],
  ["a shift id with upper case", with_((o) => { o["shift_id"] = "Local-1"; }), /shift_id/],
  ["a shift id with a slash", with_((o) => { o["shift_id"] = "a/b"; }), /shift_id/],
  ["an empty shift id", with_((o) => { o["shift_id"] = ""; }), /shift_id/],
  ["a shift id over 64 characters", with_((o) => { o["shift_id"] = "a".repeat(65); }), /shift_id/],
  ["a short sha", with_((o) => { o["base_sha"] = "abc123"; }), /base_sha/],
  ["an upper case sha", with_((o) => { o["base_sha"] = "A".repeat(40); }), /base_sha/],
  ["a ref that starts with a dash", with_((o) => { o["base_ref"] = "--upload-pack=x"; }), /base_ref/],
  ["a ref with two dots", with_((o) => { o["base_ref"] = "a..b"; }), /base_ref/],
  ["a ref with a space", with_((o) => { o["base_ref"] = "a b"; }), /base_ref/],
  ["an adapter with a space", with_((o) => { o["adapter"] = "claude code"; }), /adapter/],
  ["an unknown auth mode", with_((o) => { o["auth"] = "magic"; }), /auth must be one of/],
  ["a negative rehearsal count", with_((o) => { o["max_rehearsals"] = -1; }), /max_rehearsals/],
  ["a fractional rehearsal count", with_((o) => { o["max_rehearsals"] = 1.5; }), /max_rehearsals/],
  ["a non-numeric issue number", with_((o) => { (o["issue"] as Record<string, unknown>)["number"] = "7"; }), /issue.number/],
  ["an empty title", with_((o) => { (o["issue"] as Record<string, unknown>)["title"] = "  "; }), /issue.title/],
  ["a missing issue", with_((o) => { delete o["issue"]; }), /issue must be an object/],
  ["a missing setup command", with_((o) => { delete (o["commands"] as Record<string, unknown>)["setup"]; }), /commands.setup is required/],
  ["a missing check command", with_((o) => { delete (o["commands"] as Record<string, unknown>)["check"]; }), /commands.check is required/],
  ["a non-string command", with_((o) => { (o["commands"] as Record<string, unknown>)["extra"] = 5; }), /commands.extra must be a string/],
  ["a command name with a space", with_((o) => { (o["commands"] as Record<string, unknown>)["a b"] = "x"; }), /bad name/],
];

describe("input.json validation", () => {
  it("accepts a valid input", () => {
    const input = validateInput(GOOD);
    expect(input.shift_id).toBe(GOOD.shift_id);
    expect(input.commands["extra"]).toBe("anything");
  });

  it.each(BAD)("refuses %s", (_name, raw, message) => {
    expect(() => validateInput(raw)).toThrow(message);
  });

  it("reports every problem at once", () => {
    const raw = with_((o) => {
      o["shift_id"] = "BAD";
      o["base_sha"] = "nope";
      o["extra"] = true;
    });
    try {
      validateInput(raw);
      expect.unreachable();
    } catch (e) {
      expect(e).toBeInstanceOf(InputError);
      expect((e as InputError).problems.length).toBeGreaterThanOrEqual(3);
    }
  });

  it("refuses text that is not JSON", () => {
    expect(() => parseInput("{nope")).toThrow(/not valid JSON/);
  });

  it.each(["main", "release/1.0", "feature/x-y", "v1.2.3"])("accepts the ref %s", (ref) => {
    expect(isSaneRef(ref)).toBe(true);
  });

  it.each(["", "-x", "a..b", "a//b", "a/", "a.lock", "a@{1}", "a~1", "a:b", "a\\b", "/a", ".hidden/x"])(
    "refuses the ref %j",
    (ref) => {
      expect(isSaneRef(ref)).toBe(false);
    },
  );
});
