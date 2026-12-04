import { HttpErrorResponse, HttpInterceptorFn } from '@angular/common/http';
import { inject } from '@angular/core';
import { catchError, throwError } from 'rxjs';
import { AuthService } from './auth.service';

/** Only requests to the Api's own routes carry the token, never a request to anywhere else. */
export function isApiUrl(url: string): boolean {
  return url.startsWith('/api/');
}

/** Adds `Authorization: Bearer <token>` to `/api/` requests, and sends a 401 back to the sign-in page. */
export const authInterceptor: HttpInterceptorFn = (request, next) => {
  const auth = inject(AuthService);
  const api = isApiUrl(request.url);
  const token = auth.token();
  const outgoing = api && token ? request.clone({ setHeaders: { Authorization: `Bearer ${token}` } }) : request;
  return next(outgoing).pipe(
    catchError((error: unknown) => {
      if (api && error instanceof HttpErrorResponse && error.status === 401) {
        auth.signOut(true);
      }
      return throwError(() => error);
    }),
  );
};
