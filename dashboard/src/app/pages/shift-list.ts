import { ChangeDetectionStrategy, Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { ApiService } from '../core/api.service';
import { ACTIVE, SHIFT_STATES, Shift, isActiveState } from '../core/models';
import { StreamService, StreamStatus } from '../core/stream.service';
import { StateBadge } from '../shared/state-badge';

/** The shifts, newest first, kept up to date by the stream: a change names a shift, and that shift is fetched again. */
@Component({
  selector: 'app-shift-list',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, FormsModule, RouterLink, StateBadge],
  template: `
    <h1 tabindex="-1">Shifts</h1>
    <form class="filters" (submit)="$event.preventDefault()" aria-label="Filter shifts">
      <div>
        <label for="state">State</label>
        <select id="state" name="state" [ngModel]="state()" (ngModelChange)="setState($event)">
          <option value="">All</option>
          <option value="active">Active (not finished)</option>
          @for (s of states; track s) {
            <option [value]="s">{{ s }}</option>
          }
        </select>
      </div>
      <div>
        <label for="repo">Repository</label>
        <input
          id="repo"
          name="repo"
          type="text"
          placeholder="owner/name"
          autocomplete="off"
          spellcheck="false"
          [ngModel]="repo()"
          (ngModelChange)="setRepo($event)"
        />
      </div>
    </form>

    <p class="status" role="status" aria-live="polite">
      @switch (stream()) {
        @case ('live') { Live: changes appear as they happen. }
        @case ('connecting') { Connecting to the live feed... }
        @default { Live feed offline; trying again. }
      }
    </p>
    <p class="error" role="alert">{{ error() }}</p>

    @if (shifts().length === 0 && !loading()) {
      <p>No shifts match.</p>
    } @else {
      <table>
        <caption class="visually-hidden">Shifts, newest first</caption>
        <thead>
          <tr>
            <th scope="col">Queued</th>
            <th scope="col">Repository</th>
            <th scope="col">Issue</th>
            <th scope="col">State</th>
            <th scope="col">Source</th>
            <th scope="col">Detail</th>
          </tr>
        </thead>
        <tbody>
          @for (shift of shifts(); track shift.id) {
            <tr>
              <td>{{ shift.queuedAt | date: 'medium' }}</td>
              <td>{{ shift.repo }}</td>
              <td>#{{ shift.issue }}</td>
              <td><app-state-badge [state]="shift.state" /></td>
              <td>{{ shift.source }}</td>
              <td><a [routerLink]="['/shifts', shift.id]">Open <span class="visually-hidden">{{ shift.repo }} #{{ shift.issue }}</span></a></td>
            </tr>
          }
        </tbody>
      </table>
    }
    @if (next()) {
      <button type="button" (click)="more()" [disabled]="loading()">Load older shifts</button>
    }
  `,
})
export class ShiftListPage implements OnInit {
  private readonly api = inject(ApiService);
  private readonly streamService = inject(StreamService);
  private readonly destroyRef = inject(DestroyRef);

  protected readonly states = SHIFT_STATES;
  protected readonly state = signal('');
  protected readonly repo = signal('');
  protected readonly shifts = signal<Shift[]>([]);
  protected readonly next = signal<string | null>(null);
  protected readonly loading = signal(false);
  protected readonly error = signal('');
  protected readonly stream = signal<StreamStatus>('connecting');

  private readonly pending = new Map<string, ReturnType<typeof setTimeout>>();
  private reload: ReturnType<typeof setTimeout> | undefined;
  protected readonly filter = computed(() => ({ state: this.state(), repo: this.repo().trim() }));

  ngOnInit(): void {
    void this.load();
    const stop = this.streamService.connect({
      status: (s) => this.stream.set(s),
      change: (c) => {
        if (c.kind === 'resync') {
          void this.load();
        } else if (c.shift) {
          this.refresh(c.shift);
        }
      },
    });
    this.destroyRef.onDestroy(() => {
      stop();
      clearTimeout(this.reload);
      this.pending.forEach((timer) => clearTimeout(timer));
    });
  }

  protected setState(value: string): void {
    this.state.set(value);
    void this.load();
  }

  protected setRepo(value: string): void {
    this.repo.set(value);
    // Wait for the typing to pause, and for something that looks like owner/name, before asking.
    clearTimeout(this.reload);
    this.reload = setTimeout(() => {
      const repo = value.trim();
      if (repo === '' || /^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+$/.test(repo)) {
        void this.load();
      }
    }, 300);
  }

  protected async more(): Promise<void> {
    const cursor = this.next();
    if (!cursor) {
      return;
    }
    await this.fetch(cursor);
  }

  private async load(): Promise<void> {
    this.shifts.set([]);
    this.next.set(null);
    await this.fetch(undefined);
  }

  private async fetch(before: string | undefined): Promise<void> {
    this.loading.set(true);
    this.error.set('');
    const { state, repo } = this.filter();
    try {
      const page = await this.api.listShifts({ state, repo, before });
      // A filter that changed while this was in flight makes the answer stale.
      if (state !== this.state() || repo !== this.repo().trim()) {
        return;
      }
      this.shifts.update((current) => (before ? [...current, ...page.items] : page.items));
      this.next.set(page.next);
    } catch {
      this.error.set('The shifts could not be loaded.');
    } finally {
      this.loading.set(false);
    }
  }

  /** One shift changed: fetch it again (coalescing a burst of changes) and put it where it belongs. */
  private refresh(id: string): void {
    if (this.pending.has(id)) {
      return;
    }
    this.pending.set(
      id,
      setTimeout(() => {
        this.pending.delete(id);
        void this.apply(id);
      }, 150),
    );
  }

  private async apply(id: string): Promise<void> {
    try {
      const { shift } = await this.api.getShift(id);
      const { state, repo } = this.filter();
      const matches =
        (state === '' || state === shift.state || (state === ACTIVE && isActiveState(shift.state))) &&
        (repo === '' || repo.toLowerCase() === shift.repo);
      this.shifts.update((current) => {
        const without = current.filter((s) => s.id !== id);
        if (!matches) {
          return without;
        }
        const at = current.findIndex((s) => s.id === id);
        if (at >= 0) {
          return current.map((s) => (s.id === id ? shift : s));
        }
        // New to this list: it belongs by its queue time, newest first.
        const index = without.findIndex((s) => s.queuedAt < shift.queuedAt);
        if (index < 0) {
          // Older than everything shown: it is on a page not loaded yet.
          return this.next() ? without : [...without, shift];
        }
        return [...without.slice(0, index), shift, ...without.slice(index)];
      });
    } catch {
      // The shift went away or the Api is busy; the next change or a reload sorts it out.
    }
  }
}
