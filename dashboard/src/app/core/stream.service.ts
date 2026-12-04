import { Injectable, inject } from '@angular/core';
import { AuthService } from './auth.service';
import { StreamChange } from './models';
import { SseParser } from './sse-parser';

export type StreamStatus = 'connecting' | 'live' | 'offline';

export const STREAM_URL = '/api/v1/stream';

/** Longer than three of the server's 15-second keepalives with nothing at all: the connection is dead, so make a new one. */
const SILENCE_LIMIT_MS = 50_000;
const FIRST_RETRY_MS = 1_000;
const MAX_RETRY_MS = 15_000;

export interface StreamHandlers {
  change(change: StreamChange): void;
  status(status: StreamStatus): void;
}

/**
 * Reads the Api's server-sent events. Not `EventSource`: a browser's `EventSource` cannot set headers, and the token is
 * accepted only in the `Authorization` header (never in a query string or a cookie), so this uses `fetch` and reads the body
 * as a stream. It reconnects with a growing pause and sends `Last-Event-ID`, so the server replays what was missed; a 401
 * ends the session. The stream carries only a shift id and a kind: whoever listens refetches what it shows.
 */
@Injectable({ providedIn: 'root' })
export class StreamService {
  private readonly auth = inject(AuthService);

  /** Starts listening; call the returned function to stop. */
  connect(handlers: StreamHandlers): () => void {
    const stop = new AbortController();
    void this.run(handlers, stop.signal);
    return () => stop.abort();
  }

  private async run(handlers: StreamHandlers, stop: AbortSignal): Promise<void> {
    const parser = new SseParser();
    let pause = FIRST_RETRY_MS;
    while (!stop.aborted) {
      handlers.status('connecting');
      const connection = new AbortController();
      const abortBoth = () => connection.abort();
      stop.addEventListener('abort', abortBoth, { once: true });
      let silence: ReturnType<typeof setTimeout> | undefined;
      const watch = () => {
        clearTimeout(silence);
        silence = setTimeout(abortBoth, SILENCE_LIMIT_MS);
      };
      try {
        const token = this.auth.token();
        if (!token) {
          return;
        }
        const headers: Record<string, string> = {
          Authorization: `Bearer ${token}`,
          Accept: 'text/event-stream',
        };
        if (parser.lastEventId !== undefined) {
          headers['Last-Event-ID'] = parser.lastEventId;
        }
        watch();
        const response = await fetch(STREAM_URL, { headers, cache: 'no-store', signal: connection.signal });
        if (response.status === 401) {
          this.auth.signOut(true);
          return;
        }
        if (!response.ok || !response.body) {
          throw new Error(`the stream answered ${response.status}`);
        }

        handlers.status('live');
        pause = FIRST_RETRY_MS;
        const reader = response.body.getReader();
        const decoder = new TextDecoder();
        for (;;) {
          const { value, done } = await reader.read();
          if (done) {
            break;
          }
          watch();
          for (const message of parser.push(decoder.decode(value, { stream: true }))) {
            if (message.event === 'resync') {
              handlers.change({ kind: 'resync' });
            } else if (message.event === 'change') {
              handlers.change({ kind: 'change', shift: shiftOf(message.data) });
            }
          }
        }
      } catch {
        // Fall through to the pause below; an abort by the caller is noticed by the loop condition.
      } finally {
        clearTimeout(silence);
        stop.removeEventListener('abort', abortBoth);
      }

      if (stop.aborted) {
        return;
      }
      handlers.status('offline');
      await sleep(pause, stop);
      pause = Math.min(pause * 2, MAX_RETRY_MS);
    }
  }
}

function shiftOf(data: string): string | undefined {
  try {
    const parsed: unknown = JSON.parse(data);
    if (typeof parsed === 'object' && parsed !== null && 'shift' in parsed && typeof parsed.shift === 'string') {
      return parsed.shift;
    }
  } catch {
    // Not ours.
  }
  return undefined;
}

function sleep(ms: number, stop: AbortSignal): Promise<void> {
  return new Promise((resolve) => {
    const timer = setTimeout(resolve, ms);
    stop.addEventListener(
      'abort',
      () => {
        clearTimeout(timer);
        resolve();
      },
      { once: true },
    );
  });
}
