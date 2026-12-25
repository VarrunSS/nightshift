// The shift's time limit, as the agent host sees it. The Dispatcher kills the workbench at the profile's
// timeout and whatever was not written to the output by then is gone, so the host stops its own work a
// little earlier and uses what is left to save the agent's changes.

/** Kept back from a long limit for saving the work; a short limit keeps back a tenth. */
export const SAVE_RESERVE_MS = 60 * 1000;

export class Deadline {
  private readonly endsAt: number;

  /** `limitMs` counts from now. Without it there is no deadline (host mode). */
  constructor(
    readonly limitMs: number | undefined,
    private readonly now: () => number = () => performance.now(),
  ) {
    this.endsAt = limitMs === undefined ? Infinity : this.now() + limitMs - Math.min(SAVE_RESERVE_MS, limitMs / 10);
  }

  get expired(): boolean {
    return this.now() >= this.endsAt;
  }

  /** The shorter of `timeoutMs` and the time left. At least 1, so a step that starts too late is stopped at once. */
  cap(timeoutMs: number): number;
  cap(timeoutMs: number | undefined): number | undefined;
  cap(timeoutMs: number | undefined): number | undefined {
    if (this.limitMs === undefined) return timeoutMs;
    return Math.max(1, Math.floor(Math.min(timeoutMs ?? Infinity, this.endsAt - this.now())));
  }
}
