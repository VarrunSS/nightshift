import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { ApiService } from '../core/api.service';
import { ShiftDetail } from '../core/models';
import { StreamService } from '../core/stream.service';
import { ShiftDetailPage } from './shift-detail';

const HOSTILE_SUMMARY = '<script>window.pwned = 1</script> <img src=x onerror="window.pwned = 2"> done';

function detail(overrides: Partial<ShiftDetail['shift']> = {}, prUrl: string | null = null): ShiftDetail {
  return {
    shift: {
      id: '6f1c1f4e-7b4e-4a0e-9f3b-1d2a3b4c5d6e',
      repo: 'owner/app',
      issue: 7,
      state: 'failed',
      workbench: 'claude',
      baseRef: 'main',
      baseSha: 'abcdef0123456789',
      source: 'dashboard',
      attempt: 1,
      cancelRequested: false,
      reason: '<b>the Gatekeeper refused</b>',
      prUrl,
      queuedAt: '2026-12-04T10:00:00Z',
      finishedAt: '2026-12-04T10:05:00Z',
      ...overrides,
    },
    events: [{ id: 1, at: '2026-12-04T10:00:01Z', kind: 'refused', data: { reasons: ['<img src=x onerror=alert(1)>'] } }],
    eventsTruncated: false,
    artifacts: {
      summary: HOSTILE_SUMMARY,
      changedFiles: [{ path: '<i>weird</i>.md', added: 1, deleted: 0, binary: false }],
      changedFilesTotal: 1,
      verdict: 'refused',
      verdictReasons: ['<script>reason</script>'],
      prUrl: null,
      transcript: { available: true, lines: 2, bytes: 40, truncated: false },
    },
  };
}

async function render(shift: ShiftDetail): Promise<HTMLElement> {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      {
        provide: ApiService,
        useValue: {
          getShift: () => Promise.resolve(shift),
          getTranscript: () =>
            Promise.resolve({ from: 0, lines: ['<script>line()</script>', '<img src=x onerror=boom()>'], total: 2, next: null, truncated: false, bytes: 40 }),
        },
      },
      { provide: StreamService, useValue: { connect: () => () => undefined } },
    ],
  });
  const fixture = TestBed.createComponent(ShiftDetailPage);
  fixture.componentRef.setInput('id', shift.shift.id);
  await fixture.whenStable();
  await vi.waitFor(() => {
    fixture.detectChanges();
    expect((fixture.nativeElement as HTMLElement).querySelector('h1')?.textContent).toContain('owner/app');
  });
  await fixture.whenStable();
  return fixture.nativeElement as HTMLElement;
}

describe('ShiftDetailPage', () => {
  it('shows the agent summary, reasons, files, events and transcript as text only', async () => {
    const root = await render(detail());

    const text = root.textContent ?? '';
    expect(text).toContain(HOSTILE_SUMMARY);
    expect(text).toContain('<b>the Gatekeeper refused</b>');
    expect(text).toContain('<script>reason</script>');
    expect(text).toContain('<i>weird</i>.md');
    expect(text).toContain('<script>line()</script>');
    expect(root.querySelector('script, img, b, i, iframe')).toBeNull();
    expect((window as unknown as { pwned?: number }).pwned).toBeUndefined();
  });

  it('links a github.com pull request and nothing else', async () => {
    const good = await render(detail({ prUrl: 'https://github.com/owner/app/pull/7' }, 'https://github.com/owner/app/pull/7'));

    const link = good.querySelector<HTMLAnchorElement>('a[href^="https://github.com/"]');
    expect(link?.getAttribute('href')).toBe('https://github.com/owner/app/pull/7');
    expect(link?.getAttribute('rel')).toContain('noopener');
  });

  it('does not make a link of a URL that is not github.com', async () => {
    TestBed.resetTestingModule();

    const root = await render(detail({ prUrl: 'javascript:alert(1)' }, 'javascript:alert(1)'));

    expect(root.querySelector('a[href^="javascript"]')).toBeNull();
    expect(root.textContent).toContain('not a github.com link');
  });

  it('says so when the shift does not exist', async () => {
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        { provide: ApiService, useValue: { getShift: () => Promise.reject(new HttpErrorResponse({ status: 404 })) } },
        { provide: StreamService, useValue: { connect: () => () => undefined } },
      ],
    });
    const fixture = TestBed.createComponent(ShiftDetailPage);
    fixture.componentRef.setInput('id', 'nope');

    await vi.waitFor(() => {
      fixture.detectChanges();
      expect((fixture.nativeElement as HTMLElement).textContent).toContain('Shift not found');
    });
  });
});
