import {
  HTTP_INTERCEPTORS,
  HttpClient,
  HttpContext,
  HttpErrorResponse,
  provideHttpClient,
  withInterceptorsFromDi,
  withXhr,
} from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed, fakeAsync, tick } from '@angular/core/testing';

import { environment } from '@environments/environment';
import { errorEnvelope } from '@testing';

import { CsrfInterceptor, RETRIED_AFTER_CSRF_REFRESH } from './csrf.interceptor';
import { AuthTokenService } from '../services/auth-token.service';

describe('CsrfInterceptor', () => {
  const backendUrl = environment.backendUrl;
  let http: HttpClient;
  let httpMock: HttpTestingController;
  let auth: {
    csrfToken: string | null;
    invalidateCsrfToken: jasmine.Spy;
    ensureCsrfToken: jasmine.Spy;
  };

  beforeEach(() => {
    auth = {
      csrfToken: 'csrf-123',
      invalidateCsrfToken: jasmine.createSpy('invalidateCsrfToken').and.callFake(() => {
        auth.csrfToken = null;
      }),
      ensureCsrfToken: jasmine.createSpy('ensureCsrfToken').and.callFake(async () => {
        auth.csrfToken ??= 'csrf-fresh';
      }),
    };

    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withXhr(), withInterceptorsFromDi()),
        provideHttpClientTesting(),
        { provide: AuthTokenService, useValue: auth },
        { provide: HTTP_INTERCEPTORS, useClass: CsrfInterceptor, multi: true },
      ],
    });

    http = TestBed.inject(HttpClient);
    httpMock = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    httpMock.verify();
  });

  function expectCsrfHeader(url: string, expected: string | null): void {
    const request = httpMock.expectOne(url);
    expect(request.request.headers.get('X-CSRF-TOKEN')).toBe(expected);
    request.flush({});
  }

  for (const method of ['POST', 'PUT', 'PATCH', 'DELETE'] as const) {
    it(`adds the CSRF header to a backend ${method}`, () => {
      http.request(method, `${backendUrl}/clubs`, { body: {} }).subscribe();

      expectCsrfHeader(`${backendUrl}/clubs`, 'csrf-123');
    });
  }

  for (const method of ['GET', 'HEAD', 'OPTIONS'] as const) {
    it(`leaves a safe ${method} unchanged`, () => {
      http.request(method, `${backendUrl}/clubs`).subscribe();

      expectCsrfHeader(`${backendUrl}/clubs`, null);
    });
  }

  it('accepts a lowercase method name', () => {
    http.request('post', `${backendUrl}/clubs`, { body: {} }).subscribe();

    expectCsrfHeader(`${backendUrl}/clubs`, 'csrf-123');
  });

  it('does not leak the token to a third-party host', () => {
    http.post('https://third-party.example.com/collect', {}).subscribe();

    expectCsrfHeader('https://third-party.example.com/collect', null);
  });

  it('skips the header when no token has been fetched yet', () => {
    auth.csrfToken = null;

    http.post(`${backendUrl}/clubs`, {}).subscribe();

    expectCsrfHeader(`${backendUrl}/clubs`, null);
  });

  describe('when the API rejects the CSRF token', () => {
    const url = `${backendUrl}/profile`;

    function rejectCsrf(request: ReturnType<HttpTestingController['expectOne']>): void {
      request.flush(errorEnvelope('CSRF_VALIDATION_FAILED', 'CSRF validation failed.'), {
        status: 400,
        statusText: 'Bad Request',
      });
    }

    it('fetches a fresh token and retries the request once', fakeAsync(() => {
      let body: unknown;
      http.post(url, { name: 'x' }).subscribe((response) => (body = response));

      const first = httpMock.expectOne(url);
      expect(first.request.headers.get('X-CSRF-TOKEN')).toBe('csrf-123');
      rejectCsrf(first);
      tick();

      expect(auth.invalidateCsrfToken).toHaveBeenCalledTimes(1);
      expect(auth.ensureCsrfToken).toHaveBeenCalledTimes(1);
      const retry = httpMock.expectOne(url);
      expect(retry.request.headers.get('X-CSRF-TOKEN')).toBe('csrf-fresh');
      expect(retry.request.body).toEqual({ name: 'x' });
      expect(retry.request.context.get(RETRIED_AFTER_CSRF_REFRESH)).toBeTrue();
      retry.flush({ ok: true });

      expect(body).toEqual({ ok: true });
    }));

    it('gives up after one retry instead of looping', fakeAsync(() => {
      let failure: HttpErrorResponse | undefined;
      http.post(url, {}).subscribe({ error: (error: HttpErrorResponse) => (failure = error) });

      rejectCsrf(httpMock.expectOne(url));
      tick();
      rejectCsrf(httpMock.expectOne(url));
      tick();

      httpMock.expectNone(url);
      expect(auth.ensureCsrfToken).toHaveBeenCalledTimes(1);
      expect(failure?.status).toBe(400);
    }));

    it('does not retry a request that was already retried', fakeAsync(() => {
      let failure: HttpErrorResponse | undefined;
      http
        .post(url, {}, { context: new HttpContext().set(RETRIED_AFTER_CSRF_REFRESH, true) })
        .subscribe({ error: (error: HttpErrorResponse) => (failure = error) });

      rejectCsrf(httpMock.expectOne(url));
      tick();

      expect(auth.invalidateCsrfToken).not.toHaveBeenCalled();
      expect(failure?.status).toBe(400);
    }));

    it('passes other client errors through untouched', fakeAsync(() => {
      let failure: HttpErrorResponse | undefined;
      http.post(url, {}).subscribe({ error: (error: HttpErrorResponse) => (failure = error) });

      httpMock.expectOne(url).flush(errorEnvelope('VALIDATION_FAILED', 'Bad input.'), {
        status: 400,
        statusText: 'Bad Request',
      });
      tick();

      expect(auth.invalidateCsrfToken).not.toHaveBeenCalled();
      expect(failure?.status).toBe(400);
    }));

    it('propagates a failure to fetch the new token', fakeAsync(() => {
      auth.ensureCsrfToken.and.rejectWith(new Error('csrf endpoint down'));
      let failure: unknown;
      http.post(url, {}).subscribe({ error: (error: unknown) => (failure = error) });

      rejectCsrf(httpMock.expectOne(url));
      tick();

      httpMock.expectNone(url);
      expect((failure as Error).message).toBe('csrf endpoint down');
    }));
  });
});
