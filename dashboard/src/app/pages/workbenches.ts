import { ChangeDetectionStrategy, Component, OnInit, inject, signal } from '@angular/core';
import { ApiService } from '../core/api.service';
import { Workbench } from '../core/models';

@Component({
  selector: 'app-workbenches',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <h1 tabindex="-1">Workbenches</h1>
    <p>
      The profiles from <code>nightshift.yml</code>, read-only. Credentials are listed by name only: a value, or where a value
      comes from, never reaches this page.
    </p>
    <p class="error" role="alert">{{ error() }}</p>
    @for (w of workbenches(); track w.name) {
      <section class="card" [attr.aria-labelledby]="'wb-' + w.name">
        <h2 [id]="'wb-' + w.name">{{ w.name }}</h2>
        <dl class="facts">
          <dt>Agent</dt><dd>{{ w.agent }}@if (w.auth) { ({{ w.auth }}) }</dd>
          <dt>Credentials</dt><dd>{{ w.credentials.length === 0 ? 'none' : w.credentials.join(', ') }}</dd>
          <dt>Image</dt><dd><code>{{ w.image }}</code></dd>
          <dt>Memory</dt><dd>{{ size(w.memoryBytes) }}</dd>
          <dt>CPUs</dt><dd>{{ w.cpus }}</dd>
          <dt>Processes</dt><dd>{{ w.pids }}</dd>
          <dt>Workspace</dt><dd>{{ size(w.workspaceBytes) }}</dd>
          <dt>Timeout</dt><dd>{{ w.timeoutSeconds / 60 }} min</dd>
          <dt>Network</dt><dd>{{ w.internal ? 'none (internal)' : 'open egress' }}</dd>
          <dt>Usable</dt><dd>{{ w.usable ? 'yes' : 'no: ' + w.unusableReason }}</dd>
        </dl>
      </section>
    }
  `,
})
export class WorkbenchesPage implements OnInit {
  private readonly api = inject(ApiService);

  protected readonly workbenches = signal<Workbench[]>([]);
  protected readonly error = signal('');

  async ngOnInit(): Promise<void> {
    try {
      this.workbenches.set(await this.api.workbenches());
    } catch {
      this.error.set('The workbenches could not be loaded.');
    }
  }

  protected size(bytes: number): string {
    const gib = bytes / 1024 ** 3;
    return gib >= 1 ? `${gib} GiB` : `${bytes / 1024 ** 2} MiB`;
  }
}
