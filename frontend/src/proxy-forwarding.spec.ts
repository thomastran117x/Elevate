import {
  DEFAULT_MAX_PROXY_BODY_BYTES,
  buildForwardedHeaders,
  declaredLengthExceeds,
  isForwardingHeader,
  parseMaxBodyBytes,
  parseTrustedHops,
} from './proxy-forwarding';

describe('proxy forwarding', () => {
  describe('isForwardingHeader', () => {
    it('matches every client-controlled forwarding header, case-insensitively', () => {
      for (const name of [
        'forwarded',
        'X-Forwarded-For',
        'x-forwarded-proto',
        'x-forwarded-host',
        'x-forwarded-port',
        'X-Real-IP',
        'x-client-ip',
        'true-client-ip',
      ]) {
        expect(isForwardingHeader(name)).withContext(name).toBeTrue();
      }
    });

    it('leaves ordinary headers alone', () => {
      for (const name of [
        'authorization',
        'cookie',
        'x-csrf-token',
        'content-type',
        'forwarding',
      ]) {
        expect(isForwardingHeader(name)).withContext(name).toBeFalse();
      }
    });
  });

  describe('buildForwardedHeaders', () => {
    const edge = { remoteAddress: '203.0.113.7', encrypted: false, trustedHops: 0 };

    it('reports the socket address and scheme when this server is the edge', () => {
      expect(buildForwardedHeaders({ host: 'app.example.com' }, edge)).toEqual({
        'x-forwarded-for': '203.0.113.7',
        'x-forwarded-proto': 'http',
        'x-forwarded-host': 'app.example.com',
      });
    });

    it('ignores client-supplied forwarding headers when no proxy is trusted', () => {
      const headers = buildForwardedHeaders(
        {
          host: 'app.example.com',
          'x-forwarded-for': '1.2.3.4, 5.6.7.8',
          'x-forwarded-proto': 'https',
          'x-forwarded-host': 'evil.example',
        },
        edge,
      );

      expect(headers['x-forwarded-for']).toBe('203.0.113.7');
      expect(headers['x-forwarded-proto']).toBe('http');
      expect(headers['x-forwarded-host']).toBe('app.example.com');
    });

    it('reports https for a TLS socket', () => {
      expect(buildForwardedHeaders({}, { ...edge, encrypted: true })['x-forwarded-proto']).toBe(
        'https',
      );
    });

    it('unwraps IPv4-mapped IPv6 addresses and keeps real IPv6 addresses', () => {
      expect(
        buildForwardedHeaders({}, { ...edge, remoteAddress: '::ffff:198.51.100.4' })[
          'x-forwarded-for'
        ],
      ).toBe('198.51.100.4');
      expect(
        buildForwardedHeaders({}, { ...edge, remoteAddress: '2001:db8::1' })['x-forwarded-for'],
      ).toBe('2001:db8::1');
    });

    it('sends nothing when the socket address is unknown', () => {
      expect(buildForwardedHeaders({ host: 'app' }, { ...edge, remoteAddress: undefined })).toEqual(
        {},
      );
    });

    it('reads the client one entry left of a trusted ingress, ignoring spoofed entries', () => {
      const headers = buildForwardedHeaders(
        {
          host: 'ssr.internal',
          // The client forged 6.6.6.6; the ingress appended the real address.
          'x-forwarded-for': '6.6.6.6, 198.51.100.20',
          'x-forwarded-proto': 'http, https',
          'x-forwarded-host': 'app.example.com',
        },
        { remoteAddress: '10.0.0.5', encrypted: false, trustedHops: 1 },
      );

      expect(headers).toEqual({
        'x-forwarded-for': '198.51.100.20',
        'x-forwarded-proto': 'https',
        'x-forwarded-host': 'app.example.com',
      });
    });

    it('reads repeated header lines as one chain', () => {
      const headers = buildForwardedHeaders(
        { 'x-forwarded-for': ['6.6.6.6', '198.51.100.20'] },
        { remoteAddress: '10.0.0.5', encrypted: false, trustedHops: 1 },
      );

      expect(headers['x-forwarded-for']).toBe('198.51.100.20');
    });

    it('uses the leftmost entry when fewer proxies were in the path than trusted', () => {
      const headers = buildForwardedHeaders(
        { host: 'ssr.internal' },
        { remoteAddress: '10.0.0.5', encrypted: true, trustedHops: 2 },
      );

      expect(headers['x-forwarded-for']).toBe('10.0.0.5');
      expect(headers['x-forwarded-proto']).toBe('https');
      expect(headers['x-forwarded-host']).toBe('ssr.internal');
    });

    it('falls back to the socket scheme when a trusted proto is not http or https', () => {
      const headers = buildForwardedHeaders(
        { 'x-forwarded-for': '198.51.100.20', 'x-forwarded-proto': 'gopher' },
        { remoteAddress: '10.0.0.5', encrypted: false, trustedHops: 1 },
      );

      expect(headers['x-forwarded-proto']).toBe('http');
    });
  });

  describe('configuration parsing', () => {
    it('defaults the trusted hops to zero and accepts non-negative integers', () => {
      expect(parseTrustedHops(undefined)).toBe(0);
      expect(parseTrustedHops(' ')).toBe(0);
      expect(parseTrustedHops('2')).toBe(2);
    });

    it('rejects invalid trusted hop counts', () => {
      for (const value of ['-1', '1.5', 'one']) {
        expect(() => parseTrustedHops(value))
          .withContext(value)
          .toThrowError(/SSR_TRUSTED_PROXY_HOPS/);
      }
    });

    it('defaults the body cap and rejects invalid values', () => {
      expect(parseMaxBodyBytes(undefined)).toBe(DEFAULT_MAX_PROXY_BODY_BYTES);
      expect(parseMaxBodyBytes('1024')).toBe(1024);
      expect(() => parseMaxBodyBytes('-5')).toThrowError(/API_PROXY_MAX_BODY_BYTES/);
    });
  });

  describe('declaredLengthExceeds', () => {
    it('flags only a declared length above the limit', () => {
      expect(declaredLengthExceeds('1025', 1024)).toBeTrue();
      expect(declaredLengthExceeds('1024', 1024)).toBeFalse();
      expect(declaredLengthExceeds(['2048'], 1024)).toBeTrue();
      expect(declaredLengthExceeds(undefined, 1024)).toBeFalse();
      expect(declaredLengthExceeds('not-a-number', 1024)).toBeFalse();
    });
  });
});
