// The transcript: the agent's stdout, one JSON line at a time, scrubbed and size-bounded.
import { closeSync, openSync, writeSync } from "node:fs";
import { StringDecoder } from "node:string_decoder";

export const MAX_LINE_BYTES = 16 * 1024 * 1024;
export const MAX_TRANSCRIPT_BYTES = 50 * 1024 * 1024;

/** Splits a byte stream into lines, dropping (and reporting) any line longer than `maxLine`. */
export class LineSplitter {
  private readonly decoder = new StringDecoder("utf8");
  private pending = "";
  private skipping = false;
  private skippedLength = 0;

  constructor(
    private readonly onLine: (line: string) => void,
    private readonly onOverlong: (length: number) => void,
    private readonly maxLine: number = MAX_LINE_BYTES,
  ) {}

  push(chunk: Buffer): void {
    this.feed(this.decoder.write(chunk));
  }

  end(): void {
    this.feed(this.decoder.end());
    if (this.skipping) {
      this.onOverlong(this.skippedLength);
    } else if (this.pending.length > 0) {
      this.onLine(this.pending);
    }
    this.pending = "";
    this.skipping = false;
  }

  private feed(text: string): void {
    let start = 0;
    while (start < text.length) {
      const nl = text.indexOf("\n", start);
      const piece = nl === -1 ? text.slice(start) : text.slice(start, nl);
      if (this.skipping) {
        this.skippedLength += piece.length;
      } else {
        this.pending += piece;
        if (this.pending.length > this.maxLine) {
          this.skipping = true;
          this.skippedLength = this.pending.length;
          this.pending = "";
        }
      }
      if (nl === -1) return;
      if (this.skipping) {
        this.onOverlong(this.skippedLength);
        this.skipping = false;
        this.skippedLength = 0;
      } else {
        const line = this.pending.endsWith("\r") ? this.pending.slice(0, -1) : this.pending;
        this.pending = "";
        if (line.length > 0) this.onLine(line);
      }
      start = nl + 1;
    }
  }
}

/** Appends scrubbed lines to transcript.jsonl and stops, with a marker, at the size cap. */
export class TranscriptWriter {
  private fd: number | undefined;
  private bytes = 0;
  truncated = false;

  constructor(
    path: string,
    private readonly scrub: (text: string) => string,
    private readonly maxBytes: number = MAX_TRANSCRIPT_BYTES,
  ) {
    this.fd = openSync(path, "a");
  }

  /** A line of the agent's output (already one line). */
  line(raw: string): void {
    this.append(this.scrub(raw));
  }

  /** A line the host itself adds (a marker). */
  note(event: string, detail: Record<string, unknown> = {}): void {
    this.append(JSON.stringify({ type: "nightshift", event, ...detail }));
  }

  overlong(length: number): void {
    this.note("line_dropped", { reason: "line too long", characters: length });
  }

  private append(text: string): void {
    if (this.fd === undefined || this.truncated) return;
    const data = `${text}\n`;
    const size = Buffer.byteLength(data);
    if (this.bytes + size > this.maxBytes) {
      this.truncated = true;
      const marker = `${JSON.stringify({ type: "nightshift", event: "transcript_truncated", limit_bytes: this.maxBytes })}\n`;
      writeSync(this.fd, marker);
      return;
    }
    writeSync(this.fd, data);
    this.bytes += size;
  }

  close(): void {
    if (this.fd !== undefined) closeSync(this.fd);
    this.fd = undefined;
  }
}
