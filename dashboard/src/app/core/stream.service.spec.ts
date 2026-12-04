import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { AuthService } from './auth.service';
import { StreamChange } from './models';
import { StreamService, StreamStatus } from './stream.service';

/** A fetch response whose body is the given chunks, then the end. */
function sse(...chunks: string[]): Response {
  const encoder = new TextEncoder();
  return new Response(
    new ReadableStream({
      start(controller) {
        for (const chunk of chunks) {
          controller.enqueue(encoder.encode(chunk));
        }
        controller.close();
      },
    }),
    { status: 200, headers: { 'Content-Type': 'text/event-stream' } },
  );
}

describe('StreamService', () => {
  let auth: AuthService;

  beforeEach(() => {
    sessionStorage.clear();
    TestBed.configureTestingModule({ providers: [provideRouter([])] });
    auth = TestBed.inject(AuthService);
    vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    auth.signIn('a-generated-token');
  });

  afterEach(() => vi.restoreAllMocks());

  it('reads the stream with fetch and the Authorization header, never a query string', async () => {
    const changes: StreamChange[] = [];
    const statuses: StreamStatus[] = [];
    const fetchMock = vi.fn().mockResolvedValueOnce(sse('id: 3\nevent: change\ndata: {"shift":"s1","kind":"updated"}\n\n', 'event: resync\ndata: {}\n\n'));
    vi.stubGlobal('fetch', fetchMock);

    const stop = TestBed.inject(StreamService).connect({ change: (c) => changes.push(c), status: (s) => statuses.push(s) });
    await vi.waitFor(() => expect(changes.length).toBe(2));
    stop();

    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe('/api/v1/stream');
    expect(url).not.toContain('?');
    expect(init.headers.Authorization).toBe('Bearer a-generated-token');
    expect(init.headers['Last-Event-ID']).toBeUndefined();
    expect(changes).toEqual([{ kind: 'change', shift: 's1' }, { kind: 'resync' }]);
    expect(statuses).toContain('live');
  });

  it('reconnects with Last-Event-ID after the stream ends', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    const changes: StreamChange[] = [];
    const fetchMock = vi
      .fn()
      .mockResolvedValueOnce(sse('id: 9\nevent: change\ndata: {"shift":"s1"}\n\n'))
      .mockResolvedValue(new Promise<Response>(() => undefined));
    vi.stubGlobal('fetch', fetchMock);

    const stop = TestBed.inject(StreamService).connect({ change: (c) => changes.push(c), status: () => undefined });
    await vi.waitFor(() => expect(changes.length).toBe(1));
    await vi.advanceTimersByTimeAsync(1_100);
    stop();
    vi.useRealTimers();

    expect(fetchMock).toHaveBeenCalledTimes(2);
    expect(fetchMock.mock.calls[1][1].headers['Last-Event-ID']).toBe('9');
  });

  it('a 401 signs out and does not retry', async () => {
    const fetchMock = vi.fn().mockResolvedValue(new Response('', { status: 401 }));
    vi.stubGlobal('fetch', fetchMock);

    TestBed.inject(StreamService).connect({ change: () => undefined, status: () => undefined });
    await vi.waitFor(() => expect(auth.token()).toBeNull());

    expect(fetchMock).toHaveBeenCalledTimes(1);
  });
});
