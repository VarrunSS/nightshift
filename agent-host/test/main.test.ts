import { describe, expect, it } from "vitest";
import { main } from "../src/main.js";

describe("agent host", () => {
  it("exits cleanly while it does nothing yet", () => {
    expect(main()).toBe(0);
  });
});
