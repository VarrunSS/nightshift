import { ChangeDetectionStrategy, Component, ElementRef, inject, viewChild } from '@angular/core';
import { NavigationEnd, Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { filter } from 'rxjs';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { AuthService } from './core/auth.service';

/** The frame: a skip link, the navigation (once signed in) and the page. After each navigation focus moves to the page. */
@Component({
  selector: 'app-root',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RouterOutlet, RouterLink, RouterLinkActive],
  template: `
    <a class="skip-link" href="#main" (click)="skip($event)">Skip to the page</a>
    <header class="top">
      <span class="brand">Nightshift</span>
      @if (auth.signedIn()) {
        <nav aria-label="Main">
          <a routerLink="/shifts" routerLinkActive="current" ariaCurrentWhenActive="page">Shifts</a>
          <a routerLink="/new" routerLinkActive="current" ariaCurrentWhenActive="page">Queue an issue</a>
          <a routerLink="/workbenches" routerLinkActive="current" ariaCurrentWhenActive="page">Workbenches</a>
          <a routerLink="/health" routerLinkActive="current" ariaCurrentWhenActive="page">Health</a>
        </nav>
        <button type="button" class="link" (click)="auth.signOut(true)">Sign out</button>
      }
    </header>
    <main id="main" #main tabindex="-1">
      <router-outlet />
    </main>
  `,
})
export class App {
  protected readonly auth = inject(AuthService);
  private readonly main = viewChild.required<ElementRef<HTMLElement>>('main');

  constructor() {
    inject(Router)
      .events.pipe(
        filter((e) => e instanceof NavigationEnd),
        takeUntilDestroyed(),
      )
      .subscribe(() => {
        // Let the new page render, then put the focus at its start so a keyboard or screen reader user begins there.
        setTimeout(() => {
          const heading = this.main().nativeElement.querySelector<HTMLElement>('h1');
          (heading ?? this.main().nativeElement).focus({ preventScroll: false });
        });
      });
  }

  protected skip(event: Event): void {
    event.preventDefault();
    this.main().nativeElement.focus();
  }
}
