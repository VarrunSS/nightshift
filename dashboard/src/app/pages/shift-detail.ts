import { DatePipe } from '@angular/common';
import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  Injector,
  OnInit,
  afterNextRender,
  computed,
  inject,
  input,
  signal,
} from '@angular/core';
import { RouterLink } from '@angular/router';
import { HttpErrorResponse } from '@angular/common/http';
import { ApiService } from '../core/api.service';
import { ShiftDetail, isActiveState } from '../core/models';
import { safeGithubUrl } from '../core/safe-url';
import { StreamService } from '../core/stream.service';
import { StateBadge } from '../shared/state-badge';
import { TranscriptViewer } from '../shared/transcript-viewer';

const EVENT_DATA_LIMIT = 400;

/**
 * One shift: its state, the Gatekeeper's verdict and reasons, the pull request, the files changed, the timeline and the
 * transcript. Everything that came from the agent or a failed run (the reason, the summary, event data, transcript lines) is
 * shown as text with `{{ }}` and never as HTML. The PR link is a link only when it is an `https://github.com/` URL.
 */
@Component({
  selector: 'app-shift-detail',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, RouterLink, StateBadge, TranscriptViewer],
  template: `
    <p><a routerLink="/shifts">Back to shifts</a></p>
    @if (missing()) {
      <h1 tabindex="-1">Shift not found</h1>
    } @else if (detail(); as d) {
      <h1 tabindex="-1">{{ d.shift.repo }} #{{ d.shift.issue }}</h1>
      <p class="status" role="status" aria-live="polite">
        <app-state-badge [state]="d.shift.state" />
        @if (d.shift.cancelRequested && !isFinal()) { <span>Cancel requested; the Dispatcher will stop it.</span> }
      </p>
      <dl class="facts">
        <dt>Shift</dt><dd><code>{{ d.shift.id }}</code></dd>
        <dt>Queued</dt><dd>{{ d.shift.queuedAt | date: 'medium' }} ({{ d.shift.source }})</dd>
        @if (d.shift.finishedAt) { <dt>Finished</dt><dd>{{ d.shift.finishedAt | date: 'medium' }}</dd> }
        <dt>Workbench</dt><dd>{{ d.shift.workbench }}</dd>
        <dt>Base</dt><dd>{{ d.shift.baseRef }} @if (d.shift.baseSha) { (<code>{{ d.shift.baseSha.slice(0, 12) }}</code>) }</dd>
        <dt>Attempt</dt><dd>{{ d.shift.attempt }}</dd>
        @if (d.shift.reason) { <dt>Reason</dt><dd class="text">{{ d.shift.reason }}</dd> }
        <dt>Pull request</dt>
        <dd>
          @if (prLink(); as link) {
            <a [href]="link" rel="noopener noreferrer" target="_blank">{{ link }}</a>
          } @else if (prText()) {
            <span class="text">{{ prText() }}</span> (not a github.com link, so not linked)
          } @else {
            none
          }
        </dd>
      </dl>

      @if (active()) {
        <div class="actions">
          @if (!confirming()) {
            <button type="button" class="danger" (click)="askCancel()">Cancel shift</button>
          } @else {
            <div role="group" aria-labelledby="confirm-label" class="confirm">
              <span id="confirm-label">Cancel this shift?</span>
              <button type="button" id="confirm-cancel" class="danger" (click)="cancel()" [disabled]="cancelling()">Yes, cancel it</button>
              <button type="button" (click)="confirming.set(false)">Keep it</button>
            </div>
          }
        </div>
      }
      <p class="status" role="status" aria-live="polite">{{ message() }}</p>

      @if (d.artifacts; as a) {
        @if (a.verdict) {
          <section aria-labelledby="verdict-h">
            <h2 id="verdict-h">Gatekeeper verdict</h2>
            <p><span class="badge" [class]="'badge verdict-' + a.verdict">{{ a.verdict }}</span></p>
            @if (a.verdictReasons.length > 0) {
              <ul>
                @for (reason of a.verdictReasons; track $index) { <li class="text">{{ reason }}</li> }
              </ul>
            }
          </section>
        }

        @if (a.summary) {
          <section aria-labelledby="summary-h">
            <h2 id="summary-h">Agent summary</h2>
            <p class="hint">Written by the agent: untrusted text.</p>
            <pre class="summary">{{ a.summary }}</pre>
          </section>
        }

        @if (a.changedFiles.length > 0) {
          <section aria-labelledby="files-h">
            <h2 id="files-h">Changed files ({{ a.changedFilesTotal }})</h2>
            <p class="hint">Counted from the agent's own patch; the Gatekeeper's check is what decides.</p>
            <table>
              <thead><tr><th scope="col">File</th><th scope="col">Added</th><th scope="col">Deleted</th></tr></thead>
              <tbody>
                @for (file of a.changedFiles; track $index) {
                  <tr>
                    <td class="text">{{ file.path }}</td>
                    @if (file.binary) {
                      <td colspan="2">binary</td>
                    } @else {
                      <td>+{{ file.added }}</td>
                      <td>-{{ file.deleted }}</td>
                    }
                  </tr>
                }
              </tbody>
            </table>
            @if (a.changedFilesTotal > a.changedFiles.length) {
              <p class="hint">{{ a.changedFilesTotal - a.changedFiles.length }} more files are not listed.</p>
            }
          </section>
        }
      }

      <section aria-labelledby="timeline-h">
        <h2 id="timeline-h">Timeline</h2>
        @if (d.eventsTruncated) { <p class="hint">Only the latest events are shown.</p> }
        <ol class="timeline">
          @for (event of d.events; track event.id) {
            <li>
              <time [attr.datetime]="event.at">{{ event.at | date: 'mediumTime' }}</time>
              <strong>{{ event.kind }}</strong>
              <code class="text">{{ describe(event.data) }}</code>
            </li>
          }
        </ol>
      </section>

      @if (transcriptInfo(); as t) {
        @if (t.available) {
          <section aria-labelledby="transcript-h">
            <h2 id="transcript-h">Transcript</h2>
            <p class="hint">
              The agent's output, one JSON event per line, shown as text. {{ t.lines }} lines kept
              @if (t.truncated) { (the end of a longer transcript) }.
            </p>
            <app-transcript-viewer [lines]="transcript()" />
            @if (transcriptNext() !== null) {
              <button type="button" (click)="moreTranscript()" [disabled]="loadingTranscript()">Load more lines</button>
            }
          </section>
        }
      }
    } @else if (error()) {
      <p class="error" role="alert">{{ error() }}</p>
    } @else {
      <p>Loading...</p>
    }
  `,
})
export class ShiftDetailPage implements OnInit {
  private readonly api = inject(ApiService);
  private readonly streamService = inject(StreamService);
  private readonly destroyRef = inject(DestroyRef);
  private readonly injector = inject(Injector);

  /** The route's `:id`. */
  readonly id = input.required<string>();

  protected readonly detail = signal<ShiftDetail | null>(null);
  protected readonly missing = signal(false);
  protected readonly error = signal('');
  protected readonly message = signal('');
  protected readonly confirming = signal(false);
  protected readonly cancelling = signal(false);
  protected readonly transcript = signal<string[]>([]);
  protected readonly transcriptNext = signal<number | null>(null);
  protected readonly loadingTranscript = signal(false);

  protected readonly active = computed(() => {
    const d = this.detail();
    return d !== null && isActiveState(d.shift.state);
  });
  protected readonly transcriptInfo = computed(() => this.detail()?.artifacts?.transcript ?? null);
  protected readonly isFinal = computed(() => !this.active());
  protected readonly prLink = computed(() => safeGithubUrl(this.detail()?.shift.prUrl ?? this.detail()?.artifacts?.prUrl));
  protected readonly prText = computed(() => this.detail()?.shift.prUrl ?? this.detail()?.artifacts?.prUrl ?? null);

  private reloading: ReturnType<typeof setTimeout> | undefined;

  ngOnInit(): void {
    void this.load();
    const stop = this.streamService.connect({
      status: () => undefined,
      change: (c) => {
        if (c.kind === 'resync' || c.shift === this.id()) {
          this.scheduleReload();
        }
      },
    });
    this.destroyRef.onDestroy(() => {
      stop();
      clearTimeout(this.reloading);
    });
  }

  protected describe(data: unknown): string {
    const text = JSON.stringify(data) ?? '';
    return text === '{}' ? '' : text.length > EVENT_DATA_LIMIT ? `${text.slice(0, EVENT_DATA_LIMIT)}...` : text;
  }

  protected askCancel(): void {
    this.confirming.set(true);
    afterNextRender(() => document.getElementById('confirm-cancel')?.focus(), { injector: this.injector });
  }

  protected async cancel(): Promise<void> {
    this.cancelling.set(true);
    try {
      const result = await this.api.cancel(this.id());
      this.message.set(
        result.status === 'cancelled' ? 'The shift was cancelled.' : 'Cancel requested; the Dispatcher will stop the shift.',
      );
      this.confirming.set(false);
      await this.load();
    } catch (e) {
      this.message.set(
        e instanceof HttpErrorResponse && e.status === 409 ? 'The shift has already finished.' : 'The shift could not be cancelled.',
      );
      this.confirming.set(false);
    } finally {
      this.cancelling.set(false);
    }
  }

  protected async moreTranscript(): Promise<void> {
    const from = this.transcriptNext();
    if (from === null) {
      return;
    }
    await this.loadTranscript(from);
  }

  private scheduleReload(): void {
    clearTimeout(this.reloading);
    this.reloading = setTimeout(() => void this.load(), 150);
  }

  private async load(): Promise<void> {
    try {
      const detail = await this.api.getShift(this.id());
      this.detail.set(detail);
      this.error.set('');
      if (detail.artifacts?.transcript.available && this.transcript().length === 0 && !this.loadingTranscript()) {
        await this.loadTranscript(0);
      }
    } catch (e) {
      if (e instanceof HttpErrorResponse && e.status === 404) {
        this.missing.set(true);
      } else if (this.detail() === null) {
        this.error.set('The shift could not be loaded.');
      }
    }
  }

  private async loadTranscript(from: number): Promise<void> {
    this.loadingTranscript.set(true);
    try {
      const page = await this.api.getTranscript(this.id(), from);
      this.transcript.update((lines) => (from === 0 ? page.lines : [...lines, ...page.lines]));
      this.transcriptNext.set(page.next);
    } catch {
      this.message.set('The transcript could not be loaded.');
    } finally {
      this.loadingTranscript.set(false);
    }
  }
}
