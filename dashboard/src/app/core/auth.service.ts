import { Injectable, computed, inject, signal } from '@angular/core';
import { Router } from '@angular/router';

export const TOKEN_KEY = 'nightshift.token';

/**
 * Holds the per-install dashboard token for this browser tab, in `sessionStorage` only: it is gone when the tab closes, and
 * never goes to `localStorage`, a cookie or a URL. The trade-off is that script running in this page could read it, so the
 * defence is the page CSP (no inline script, own origin only) and that nothing here renders untrusted text as HTML.
 * The token goes out as `Authorization: Bearer` from the HTTP interceptor and from the stream client.
 */
@Injectable({ providedIn: 'root' })
export class AuthService {
  private readonly router = inject(Router);
  private readonly value = signal<string | null>(read());

  readonly token = this.value.asReadonly();
  readonly signedIn = computed(() => this.value() !== null);

  signIn(token: string): void {
    const trimmed = token.trim();
    try {
      sessionStorage.setItem(TOKEN_KEY, trimmed);
    } catch {
      // Storage may be unavailable; the token still works for this page's lifetime.
    }
    this.value.set(trimmed);
  }

  /** Forgets the token. With `redirect`, goes back to the sign-in page (a 401 from the Api does this). */
  signOut(redirect = false): void {
    try {
      sessionStorage.removeItem(TOKEN_KEY);
    } catch {
      // Nothing to clear.
    }
    this.value.set(null);
    if (redirect) {
      void this.router.navigateByUrl('/sign-in');
    }
  }
}

function read(): string | null {
  try {
    const stored = sessionStorage.getItem(TOKEN_KEY);
    return stored && stored.length > 0 ? stored : null;
  } catch {
    return null;
  }
}
