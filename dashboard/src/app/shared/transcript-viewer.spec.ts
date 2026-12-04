import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { TranscriptViewer } from './transcript-viewer';

const HOSTILE = [
  '{"type":"text","text":"<script>window.pwned = 1</script>"}',
  '<img src=x onerror="window.pwned = 2">',
  '<b>bold</b> &amp; <iframe src="https://evil.example"></iframe>',
];

@Component({ imports: [TranscriptViewer], template: `<app-transcript-viewer [lines]="lines()" />` })
class Host {
  readonly lines = signal<string[]>(HOSTILE);
}

describe('TranscriptViewer', () => {
  it('renders a transcript as text: markup in it stays literal and nothing runs', async () => {
    const fixture = TestBed.createComponent(Host);
    await fixture.whenStable();
    const root = fixture.nativeElement as HTMLElement;

    const pre = root.querySelector('pre');
    expect(pre).not.toBeNull();
    expect(pre!.textContent).toBe(HOSTILE.join('\n'));
    expect(root.querySelector('script, img, iframe, b')).toBeNull();
    expect(root.querySelectorAll('*').length).toBe(2); // app-transcript-viewer and pre, nothing parsed out of the text
    expect((window as unknown as { pwned?: number }).pwned).toBeUndefined();
  });

  it('shows more lines when they are added', async () => {
    const fixture = TestBed.createComponent(Host);
    await fixture.whenStable();

    fixture.componentInstance.lines.set([...HOSTILE, 'one more']);
    await fixture.whenStable();

    expect((fixture.nativeElement as HTMLElement).querySelector('pre')!.textContent).toContain('one more');
  });
});
