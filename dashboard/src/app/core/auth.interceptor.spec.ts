import { HttpClient, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { AuthService } from './auth.service';
import { authInterceptor } from './auth.interceptor';

describe('authInterceptor', () => {
  let http: HttpClient;
  let controller: HttpTestingController;
  let auth: AuthService;
  let navigate: ReturnType<typeof vi.spyOn>;

  beforeEach(() => {
    sessionStorage.clear();
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideHttpClient(withInterceptors([authInterceptor])),
        provideHttpClientTesting(),
      ],
    });
    http = TestBed.inject(HttpClient);
    controller = TestBed.inject(HttpTestingController);
    auth = TestBed.inject(AuthService);
    navigate = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
  });

  afterEach(() => controller.verify());

  it('sends the token as a bearer header on /api/ requests', () => {
    auth.signIn('a-generated-token');

    http.get('/api/v1/shifts').subscribe();

    const request = controller.expectOne('/api/v1/shifts');
    expect(request.request.headers.get('Authorization')).toBe('Bearer a-generated-token');
    request.flush({});
  });

  it('never puts the token in the URL', () => {
    auth.signIn('a-generated-token');

    http.get('/api/v1/shifts').subscribe();

    const request = controller.expectOne((r) => r.url.startsWith('/api/'));
    expect(request.request.urlWithParams).not.toContain('a-generated-token');
    request.flush({});
  });

  it('adds no header without a token, and none to a request that is not for the Api', () => {
    http.get('/api/v1/health').subscribe();
    auth.signIn('a-generated-token');
    http.get('https://example.invalid/x').subscribe();
    http.get('/assets/x.json').subscribe();

    const [noToken] = controller.match('/api/v1/health');
    expect(noToken.request.headers.has('Authorization')).toBe(false);
    noToken.flush({});
    const other = controller.expectOne('https://example.invalid/x');
    expect(other.request.headers.has('Authorization')).toBe(false);
    other.flush({});
    const asset = controller.expectOne('/assets/x.json');
    expect(asset.request.headers.has('Authorization')).toBe(false);
    asset.flush({});
  });

  it('a 401 from the Api forgets the token and goes back to sign-in, and the caller still sees the error', () => {
    auth.signIn('a-generated-token');
    let status = 0;

    http.get('/api/v1/shifts').subscribe({ error: (e) => (status = e.status) });
    controller.expectOne('/api/v1/shifts').flush('', { status: 401, statusText: 'Unauthorized' });

    expect(status).toBe(401);
    expect(auth.token()).toBeNull();
    expect(navigate).toHaveBeenCalledWith('/sign-in');
  });

  it('another error leaves the session alone', () => {
    auth.signIn('a-generated-token');

    http.get('/api/v1/shifts').subscribe({ error: () => undefined });
    controller.expectOne('/api/v1/shifts').flush('', { status: 500, statusText: 'Server Error' });

    expect(auth.token()).toBe('a-generated-token');
    expect(navigate).not.toHaveBeenCalled();
  });
});
