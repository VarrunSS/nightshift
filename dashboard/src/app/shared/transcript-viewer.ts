import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';

/**
 * The agent's transcript, as preformatted text. The lines are untrusted (they may hold `<script>` or `<img onerror>`);
 * they are bound with `{{ }}` interpolation, which sets a text node, so nothing in them is ever parsed as markup.
 */
@Component({
  selector: 'app-transcript-viewer',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `<pre class="transcript" tabindex="0" [attr.aria-label]="label()">{{ text() }}</pre>`,
})
export class TranscriptViewer {
  readonly lines = input.required<readonly string[]>();
  readonly label = input('Transcript');

  protected readonly text = computed(() => this.lines().join('\n'));
}
