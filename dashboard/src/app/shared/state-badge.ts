import { ChangeDetectionStrategy, Component, input } from '@angular/core';

/** A shift's state as text with a colour class; the word is always there, so colour is never the only signal. */
@Component({
  selector: 'app-state-badge',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `<span class="badge" [class]="'badge state-' + state()">{{ state() }}</span>`,
})
export class StateBadge {
  readonly state = input.required<string>();
}
