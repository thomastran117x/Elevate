import { HttpParameterCodec, HttpParams } from '@angular/common/http';

/**
 * Encodes query parameters with `encodeURIComponent`.
 *
 * Angular's default `HttpUrlEncodingCodec` leaves `+`, `=`, `@`, `:`, `$`, `,` and `;` as they
 * are. ASP.NET decodes a literal `+` in a query string as a space, so free text such as a
 * moderation reason ("Spam + phishing") would reach the server changed. Use this codec for
 * any parameter that carries text a person typed.
 */
export class StrictHttpParameterCodec implements HttpParameterCodec {
  encodeKey(key: string): string {
    return encodeURIComponent(key);
  }

  encodeValue(value: string): string {
    return encodeURIComponent(value);
  }

  decodeKey(key: string): string {
    return decodeURIComponent(key);
  }

  decodeValue(value: string): string {
    return decodeURIComponent(value);
  }
}

/** Query parameters encoded with {@link StrictHttpParameterCodec}. */
export function strictHttpParams(values: Record<string, string>): HttpParams {
  return new HttpParams({ encoder: new StrictHttpParameterCodec(), fromObject: values });
}
