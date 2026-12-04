import { inject } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { AuthService } from './auth.service';

/** Pages other than sign-in need a token in this tab; without one, go and ask for it. */
export const authGuard: CanActivateFn = () => {
  const auth = inject(AuthService);
  return auth.signedIn() ? true : inject(Router).createUrlTree(['/sign-in']);
};
