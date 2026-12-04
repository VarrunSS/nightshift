import { SseParser } from './sse-parser';

function all(parser: SseParser, chunks: string[]) {
  return chunks.flatMap((chunk) => parser.push(chunk));
}

describe('SseParser', () => {
  it('reads a whole message', () => {
    const messages = new SseParser().push('id: 7\nevent: change\ndata: {"shift":"a"}\n\n');

    expect(messages).toEqual([{ event: 'change', data: '{"shift":"a"}', id: '7' }]);
  });

  it('gives the same result however the text is cut into chunks', () => {
    const text = 'retry: 3000\n\nid: 1\nevent: change\ndata: one\n\n: keepalive\n\nid: 2\nevent: change\ndata: two\n\n';
    const whole = new SseParser().push(text);

    for (let size = 1; size <= text.length; size++) {
      const parser = new SseParser();
      const chunks: string[] = [];
      for (let i = 0; i < text.length; i += size) {
        chunks.push(text.slice(i, i + size));
      }
      expect(all(parser, chunks)).toEqual(whole);
    }
    expect(whole.map((m) => m.data)).toEqual(['one', 'two']);
  });

  it('does not dispatch until the blank line', () => {
    const parser = new SseParser();

    expect(parser.push('event: change\ndata: x\n')).toEqual([]);
    expect(parser.push('\n')).toEqual([{ event: 'change', data: 'x', id: undefined }]);
  });

  it('ignores comments, including the keepalive, and retry', () => {
    const messages = new SseParser().push(': keepalive\n\nretry: 3000\n\n: another\ndata: kept\n\n');

    expect(messages).toEqual([{ event: 'message', data: 'kept', id: undefined }]);
  });

  it('joins several data lines with a newline', () => {
    const messages = new SseParser().push('data: first\ndata: second\ndata:\ndata: fourth\n\n');

    expect(messages[0].data).toBe('first\nsecond\n\nfourth');
  });

  it('handles CRLF and a lone CR, even when the pair is split between chunks', () => {
    const parser = new SseParser();

    const messages = all(parser, ['data: a\r', '\n\r', '\ndata: b\r\r', 'data: c\n\n']);

    expect(messages.map((m) => m.data)).toEqual(['a', 'b', 'c']);
  });

  it('keeps the last id across messages and exposes it for Last-Event-ID', () => {
    const parser = new SseParser();

    const messages = parser.push('id: 4\ndata: a\n\ndata: b\n\n');

    expect(messages.map((m) => m.id)).toEqual(['4', '4']);
    expect(parser.lastEventId).toBe('4');
  });

  it('removes only one leading space from a value', () => {
    expect(new SseParser().push('data:  two spaces\n\n')[0].data).toBe(' two spaces');
    expect(new SseParser().push('data:none\n\n')[0].data).toBe('none');
  });

  it('treats a field with no colon as a field with an empty value', () => {
    expect(new SseParser().push('data\n\n')[0].data).toBe('');
  });

  it('skips a byte order mark at the start and dispatches nothing for a blank line with no data', () => {
    const parser = new SseParser();

    expect(parser.push('﻿data: x\n\n\n\n')).toEqual([{ event: 'message', data: 'x', id: undefined }]);
  });

  it('keeps an event name only for its own message', () => {
    const messages = new SseParser().push('event: resync\ndata: {}\n\ndata: plain\n\n');

    expect(messages.map((m) => m.event)).toEqual(['resync', 'message']);
  });

  it('leaves text that looks like markup exactly as it came', () => {
    const messages = new SseParser().push('data: <script>alert(1)</script>\n\n');

    expect(messages[0].data).toBe('<script>alert(1)</script>');
  });
});
