import { afterAll, describe, expect, it } from "vitest";
import { Deadline } from "../src/deadline.js";
import { cleanTempDirs, installPrePush, makeFixture, runShift } from "./helpers.js";

afterAll(cleanTempDirs);

describe("Deadline", () => {
  it("keeps a minute of a long limit back for saving the work", () => {
    const deadline = new Deadline(20 * 60_000, () => 0);
    expect(deadline.cap(60 * 60_000)).toBe(19 * 60_000);
  });

  it("keeps a tenth of a short limit back", () => {
    const deadline = new Deadline(100_000, () => 0);
    expect(deadline.cap(undefined)).toBe(90_000);
  });

  it("leaves a shorter timeout alone and shrinks as time passes", () => {
    let now = 0;
    const deadline = new Deadline(100_000, () => now);
    expect(deadline.cap(5_000)).toBe(5_000);
    now = 87_000;
    expect(deadline.cap(5_000)).toBe(3_000);
    expect(deadline.expired).toBe(false);
    now = 90_000;
    expect(deadline.expired).toBe(true);
    expect(deadline.cap(5_000)).toBe(1);
  });

  it("changes nothing when there is no limit", () => {
    const deadline = new Deadline(undefined, () => 1e12);
    expect(deadline.cap(5_000)).toBe(5_000);
    expect(deadline.cap(undefined)).toBeUndefined();
    expect(deadline.expired).toBe(false);
  });
});

describe("a shift that reaches its time limit", () => {
  it("stops the agent and keeps both its commits and its uncommitted files", async () => {
    const run = await runShift({ env: { FAKE_MODE: "hang", NIGHTSHIFT_TIME_LIMIT_MS: "15000" } });
    expect(run.code).toBe(1);
    expect(run.result.status).toBe("failed");
    expect(run.result.reason).toMatch(/ran out of time/);
    expect(run.result.commits).toBe(2);
    expect(run.has("shift.bundle")).toBe(true);
    expect(run.out("changes.patch")).toContain("agent-change.txt");
    expect(run.out("changes.patch")).toContain("uncommitted.txt");
  });

  it("does not start another agent round when a hook uses up the time", async () => {
    const fixture = makeFixture();
    installPrePush(fixture.workdir, "sleep 60");
    const run = await runShift({ fixture, env: { FAKE_MODE: "edit", NIGHTSHIFT_TIME_LIMIT_MS: "15000" } });
    expect(run.result.status).toBe("failed");
    expect(run.result.reason).toMatch(/ran out of time/);
    expect(run.invocations).toHaveLength(1);
    expect(run.has("shift.bundle")).toBe(true);
  });
});
