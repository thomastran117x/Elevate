import { Injectable } from '@angular/core';
import {
  HttpContextToken,
  HttpInterceptor,
  HttpRequest,
  HttpHandler,
  HttpEvent,
} from '@angular/common/http';
import { Observable, from, throwError } from 'rxjs';
import { catchError, switchMap } from 'rxjs/operators';
import { AuthTokenService } from '../services/auth-token.service';
import {
  CSRF_VALIDATION_FAILED_ERROR_CODE,
  isApiClientErrorCode,
} from '../models/api-client-error.model';
import { environment } from '../../../../environments/environment';

/** Marks a request that has already been retried once with a freshly fetched CSRF token. */
export const RETRIED_AFTER_CSRF_REFRESH = new HttpContextToken<boolean>(() => false);

const UNSAFE_METHODS = ['POST', 'PUT', 'PATCH', 'DELETE'];

@Injectable()
export class CsrfInterceptor implements HttpInterceptor {
  constructor(private auth: AuthTokenService) {}

  intercept(req: HttpRequest<any>, next: HttpHandler): Observable<HttpEvent<any>> {
    const isBackendCall = req.url.startsWith(environment.backendUrl);
    const isUnsafeMethod = UNSAFE_METHODS.includes(req.method.toUpperCase());

    if (!isBackendCall || !isUnsafeMethod) {
      return next.handle(req);
    }

    return next.handle(this.withCsrfHeader(req)).pipe(
      catchError((error: unknown) => {
        // A rejected token usually means the cached one predates a key-ring change (a deploy or
        // another replica), not that the user is signed out: fetch a new one and retry, once.
        if (
          req.context.get(RETRIED_AFTER_CSRF_REFRESH) ||
          !isApiClientErrorCode(error, CSRF_VALIDATION_FAILED_ERROR_CODE)
        ) {
          return throwError(() => error);
        }

        this.auth.invalidateCsrfToken();
        const retryReq = req.clone({ context: req.context.set(RETRIED_AFTER_CSRF_REFRESH, true) });
        return from(this.auth.ensureCsrfToken()).pipe(
          switchMap(() => next.handle(this.withCsrfHeader(retryReq))),
        );
      }),
    );
  }

  private withCsrfHeader(req: HttpRequest<any>): HttpRequest<any> {
    const csrf = this.auth.csrfToken;
    return csrf ? req.clone({ setHeaders: { 'X-CSRF-TOKEN': csrf } }) : req;
  }
}
