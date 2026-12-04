import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { AuthService, TOKEN_KEY } from './auth.service';

describe('AuthService', () => {
  beforeEach(() => {
    sessionStorage.clear();
    localStorage.clear();
    TestBed.configureTestingModule({ providers: [provideRouter([])] });
  });

  it('keeps the token in sessionStorage only', () => {
    const auth = TestBed.inject(AuthService);

    auth.signIn('  a-generated-token  ');

    expect(auth.token()).toBe('a-generated-token');
    expect(auth.signedIn()).toBe(true);
    expect(sessionStorage.getItem(TOKEN_KEY)).toBe('a-generated-token');
    expect(localStorage.length).toBe(0);
    expect(document.cookie).toBe('');
  });

  it('starts signed in when the tab already holds a token', () => {
    sessionStorage.setItem(TOKEN_KEY, 'kept');

    expect(TestBed.inject(AuthService).token()).toBe('kept');
  });

  it('forgets the token on sign-out and can go back to the sign-in page', async () => {
    const auth = TestBed.inject(AuthService);
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    auth.signIn('x-token');

    auth.signOut(true);

    expect(auth.token()).toBeNull();
    expect(sessionStorage.getItem(TOKEN_KEY)).toBeNull();
    expect(navigate).toHaveBeenCalledWith('/sign-in');
  });
});
