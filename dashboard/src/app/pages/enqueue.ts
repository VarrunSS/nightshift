import { HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { ApiService } from '../core/api.service';
import { EnqueueResult } from '../core/models';

@Component({
  selector: 'app-enqueue',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule, RouterLink],
  template: `
    <h1 tabindex="-1">Queue an issue</h1>
    <p>
      Queues one issue for a shift. Only repositories listed in <code>poller.repos</code> in <code>nightshift.yml</code> are
      accepted, the same list the webhook, the poller and the CLI use. The Dispatcher still re-reads the issue and checks it is
      open and labelled <code>nightshift:ready</code> before it does any work.
    </p>
    <form (ngSubmit)="submit()" class="stack">
      <label for="repo">Repository</label>
      <input id="repo" name="repo" type="text" placeholder="owner/name" required autocomplete="off" spellcheck="false"
             [ngModel]="repo()" (ngModelChange)="repo.set($event)" />
      <label for="issue">Issue number</label>
      <input id="issue" name="issue" type="number" min="1" step="1" required inputmode="numeric"
             [ngModel]="issue()" (ngModelChange)="issue.set($event)" />
      <button type="submit" [disabled]="busy()">Queue shift</button>
    </form>
    <p class="error" role="alert">{{ error() }}</p>
    <p class="status" role="status" aria-live="polite">
      @if (result(); as r) {
        @if (r.status === 'queued') {
          Queued {{ r.repo }} on workbench {{ r.workbench }}.
        } @else {
          That issue already has a shift queued or running.
        }
        @if (r.id) { <a [routerLink]="['/shifts', r.id]">Open the shift</a> }
      }
    </p>
  `,
})
export class EnqueuePage {
  private readonly api = inject(ApiService);

  protected readonly repo = signal('');
  protected readonly issue = signal<number | null>(null);
  protected readonly busy = signal(false);
  protected readonly error = signal('');
  protected readonly result = signal<EnqueueResult | null>(null);

  protected async submit(): Promise<void> {
    const issue = this.issue();
    this.error.set('');
    this.result.set(null);
    if (!/^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+$/.test(this.repo().trim())) {
      this.error.set('Enter the repository as owner/name.');
      return;
    }
    if (issue === null || !Number.isInteger(issue) || issue < 1) {
      this.error.set('Enter the issue number, a whole number from 1.');
      return;
    }
    this.busy.set(true);
    try {
      this.result.set(await this.api.enqueue(this.repo().trim(), issue));
    } catch (e) {
      this.error.set(explain(e));
    } finally {
      this.busy.set(false);
    }
  }
}

function explain(error: unknown): string {
  if (error instanceof HttpErrorResponse) {
    const body: unknown = error.error;
    if (typeof body === 'object' && body !== null && 'error' in body && typeof body.error === 'string') {
      return body.error;
    }
    return `The Api answered ${error.status}.`;
  }
  return 'Something went wrong.';
}
