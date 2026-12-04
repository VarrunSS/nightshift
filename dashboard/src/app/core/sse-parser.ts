export interface SseMessage {
  /** The `event:` field; `message` when there was none. */
  event: string;
  /** The `data:` lines joined with a newline. */
  data: string;
  /** The last `id:` seen on this stream (it persists across messages, as the SSE spec says). */
  id: string | undefined;
}

/**
 * An incremental parser for a `text/event-stream` body, fed whatever text arrives in whatever chunks it arrives in.
 * A line may be split across chunks, and so may a CRLF. Comment lines (starting with a colon, such as the server's
 * keepalive) are ignored. A message is complete at a blank line; a blank line with no data lines dispatches nothing.
 */
export class SseParser {
  private partial = '';
  private skipLineFeed = false;
  private started = false;
  private event = '';
  private data: string[] = [];
  private id: string | undefined;

  /** The id of the last message that carried one, for `Last-Event-ID` when reconnecting. */
  get lastEventId(): string | undefined {
    return this.id;
  }

  push(chunk: string): SseMessage[] {
    const messages: SseMessage[] = [];
    let text = chunk;
    if (!this.started && text.length > 0) {
      this.started = true;
      if (text.charCodeAt(0) === 0xfeff) {
        text = text.slice(1);
      }
    }

    for (const char of text) {
      if (this.skipLineFeed) {
        this.skipLineFeed = false;
        if (char === '\n') {
          continue;
        }
      }
      if (char === '\r' || char === '\n') {
        this.skipLineFeed = char === '\r';
        const message = this.line(this.partial);
        this.partial = '';
        if (message) {
          messages.push(message);
        }
      } else {
        this.partial += char;
      }
    }
    return messages;
  }

  private line(line: string): SseMessage | null {
    if (line === '') {
      const hadData = this.data.length > 0;
      const message: SseMessage | null = hadData
        ? { event: this.event || 'message', data: this.data.join('\n'), id: this.id }
        : null;
      this.event = '';
      this.data = [];
      return message;
    }
    if (line.startsWith(':')) {
      return null;
    }

    const colon = line.indexOf(':');
    const field = colon < 0 ? line : line.slice(0, colon);
    let value = colon < 0 ? '' : line.slice(colon + 1);
    if (value.startsWith(' ')) {
      value = value.slice(1);
    }

    switch (field) {
      case 'event':
        this.event = value;
        break;
      case 'data':
        this.data.push(value);
        break;
      case 'id':
        if (!value.includes('\0')) {
          this.id = value;
        }
        break;
      default:
        // `retry` and unknown fields are ignored: the client owns its own reconnect timing.
        break;
    }
    return null;
  }
}
