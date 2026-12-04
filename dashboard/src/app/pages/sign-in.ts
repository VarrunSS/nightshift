import { HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { ApiService } from '../core/api.service';
import { AuthService } from '../core/auth.service';

@Component({
  selector: 'app-sign-in',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule],
  template: `
    <h1 tabindex="-1">Sign in</h1>
    <p>
      Paste the dashboard token. It is the value of <code>NIGHTSHIFT_DASHBOARD_TOKEN</code> in the <code>.env</code> file
      the stack was started with. It is kept for this browser tab only and is sent as a bearer token with each request.
    </p>
    <form (ngSubmit)="submit()" class="stack">
      <label for="token">Dashboard token</label>
      <input
        id="token"
        name="token"
        type="password"
        autocomplete="off"
        spellcheck="false"
        required
        [ngModel]="token()"
        (ngModelChange)="token.set($event)"
        [attr.aria-invalid]="error() ? 'true' : null"
        aria-describedby="token-error"
      />
      <p id="token-error" class="error" role="alert">{{ error() }}</p>
      <button type="submit" [disabled]="busy() || token().trim().length === 0">Sign in</button>
    </form>
  `,
})
export class SignInPage {
  private readonly auth = inject(AuthService);
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);

  protected readonly token = signal('');
  protected readonly error = signal('');
  protected readonly busy = signal(false);

  protected async submit(): Promise<void> {
    if (this.busy() || this.token().trim().length === 0) {
      return;
    }
    this.busy.set(true);
    this.error.set('');
    this.auth.signIn(this.token());
    try {
      await this.api.whoami();
      this.token.set('');
      await this.router.navigateByUrl('/shifts');
    } catch (e) {
      this.auth.signOut();
      this.error.set(explain(e));
    } finally {
      this.busy.set(false);
    }
  }
}

function explain(error: unknown): string {
  if (error instanceof HttpErrorResponse) {
    if (error.status === 401) {
      return 'That token was not accepted.';
    }
    if (error.status === 421) {
      return 'The Api refused this address. Open the dashboard at http://127.0.0.1:8080 or http://localhost:8080.';
    }
    if (error.status === 0) {
      return 'The Api could not be reached.';
    }
    return `The Api answered ${error.status}.`;
  }
  return 'Something went wrong.';
}
