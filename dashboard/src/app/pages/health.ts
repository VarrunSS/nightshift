import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, OnInit, inject, signal } from '@angular/core';
import { ApiService } from '../core/api.service';
import { Health } from '../core/models';

const REFRESH_MS = 10_000;

@Component({
  selector: 'app-health',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe],
  template: `
    <h1 tabindex="-1">Health</h1>
    <p class="error" role="alert">{{ error() }}</p>
    @if (health(); as h) {
      <p role="status" aria-live="polite">
        <span class="badge" [class]="'badge health-' + h.status">{{ h.status }}</span>
      </p>
      <dl class="facts">
        <dt>Database</dt><dd>{{ h.database.reachable ? 'reachable' : 'not reachable' }}</dd>
        <dt>Migrations</dt>
        <dd>
          {{ h.database.migrationsApplied ? 'all applied' : 'not all applied' }}
          @if (h.database.latestMigration) { (latest <code>{{ h.database.latestMigration }}</code>) }
        </dd>
        <dt>Queued shifts</dt><dd>{{ h.queued }}</dd>
        <dt>Active shifts</dt><dd>{{ h.dispatcher.activeShifts }}</dd>
        <dt>Dispatcher heartbeat</dt>
        <dd>
          @if (h.dispatcher.heartbeatAgeSeconds !== null) {
            {{ h.dispatcher.heartbeatAgeSeconds.toFixed(0) }} s ago (the newest lease renewal of a running shift)
          } @else {
            not known: no shift is running, and there is no other heartbeat
          }
        </dd>
      </dl>
      <h2>Paused accounts</h2>
      @if (h.pausedAccounts.length === 0) {
        <p>None.</p>
      } @else {
        <ul>
          @for (a of h.pausedAccounts; track a.name) {
            <li>{{ a.name }} until {{ a.until | date: 'medium' }} <span class="text">{{ a.reason }}</span></li>
          }
        </ul>
      }
    }
  `,
})
export class HealthPage implements OnInit {
  private readonly api = inject(ApiService);
  private readonly destroyRef = inject(DestroyRef);

  protected readonly health = signal<Health | null>(null);
  protected readonly error = signal('');

  ngOnInit(): void {
    void this.load();
    const timer = setInterval(() => void this.load(), REFRESH_MS);
    this.destroyRef.onDestroy(() => clearInterval(timer));
  }

  private async load(): Promise<void> {
    try {
      this.health.set(await this.api.health());
      this.error.set('');
    } catch {
      this.error.set('The health report could not be loaded.');
    }
  }
}
