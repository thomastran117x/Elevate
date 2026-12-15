/**
 * Forwarding rules for the SSR server's `/api` proxy (HTTP and WebSocket).
 *
 * The backend trusts `X-Forwarded-For` and `X-Forwarded-Proto` only from this proxy, so this
 * proxy must never pass on values a client chose. It drops every inbound forwarding header and
 * sets a single-entry `X-Forwarded-For`/`X-Forwarded-Proto` pair itself. Single entries keep the
 * backend's `ForwardLimit` at 1 and its header-symmetry check satisfied, whatever sits in front.
 *
 * When an ingress or load balancer that this server trusts sits in front of it, set
 * `SSR_TRUSTED_PROXY_HOPS` to the number of such hops. The client is then read that many entries
 * from the right of the inbound chain; anything further left was written by the client and is
 * ignored.
 *
 * Kept free of Node imports so it can be unit tested in the browser test runner.
 */

export type InboundHeaders = Readonly<Record<string, string | string[] | undefined>>;

export interface ForwardingSource {
  /** The TCP peer address of this request (`socket.remoteAddress`). */
  readonly remoteAddress: string | undefined;
  /** Whether this server's own socket is TLS. */
  readonly encrypted: boolean;
  /** How many proxies in front of this server are trusted to append forwarding headers. */
  readonly trustedHops: number;
}

export const DEFAULT_MAX_PROXY_BODY_BYTES = 6 * 1024 * 1024;

const forwardingHeaderNames = new Set(['forwarded', 'x-real-ip', 'x-client-ip', 'true-client-ip']);

/** True for headers that describe the client or route and must only be set by this proxy. */
export function isForwardingHeader(name: string): boolean {
  const lower = name.toLowerCase();
  return lower.startsWith('x-forwarded-') || forwardingHeaderNames.has(lower);
}

/** The `X-Forwarded-*` headers to send upstream, or none when the client address is unknown. */
export function buildForwardedHeaders(
  inbound: InboundHeaders,
  source: ForwardingSource,
): Record<string, string> {
  const ownAddress = normalizeAddress(source.remoteAddress);
  if (!ownAddress) {
    // Sending a protocol without an address would break the backend's symmetry check anyway.
    return {};
  }

  const ownProto = source.encrypted ? 'https' : 'http';
  const hops = source.trustedHops;
  const trustedChain = (name: string) => (hops > 0 ? headerList(inbound[name]) : []);

  const client = pickFromRight([...trustedChain('x-forwarded-for'), ownAddress], hops);
  const proto = pickFromRight([...trustedChain('x-forwarded-proto'), ownProto], hops).toLowerCase();
  const host = trustedChain('x-forwarded-host').at(-1) ?? firstValue(inbound['host']);

  const headers: Record<string, string> = {
    'x-forwarded-for': client,
    'x-forwarded-proto': proto === 'https' || proto === 'http' ? proto : ownProto,
  };
  if (host) {
    headers['x-forwarded-host'] = host;
  }
  return headers;
}

/** Parses `SSR_TRUSTED_PROXY_HOPS`; anything but a non-negative integer is a startup error. */
export function parseTrustedHops(value: string | undefined): number {
  return parseNonNegativeInteger('SSR_TRUSTED_PROXY_HOPS', value, 0);
}

/** Parses `API_PROXY_MAX_BODY_BYTES`; anything but a non-negative integer is a startup error. */
export function parseMaxBodyBytes(value: string | undefined): number {
  return parseNonNegativeInteger('API_PROXY_MAX_BODY_BYTES', value, DEFAULT_MAX_PROXY_BODY_BYTES);
}

/** True when a declared `Content-Length` already exceeds the limit, before reading the body. */
export function declaredLengthExceeds(
  contentLength: string | string[] | undefined,
  limit: number,
): boolean {
  const declared = Number(firstValue(contentLength));
  return Number.isFinite(declared) && declared > limit;
}

function parseNonNegativeInteger(
  name: string,
  value: string | undefined,
  fallback: number,
): number {
  if (value === undefined || value.trim() === '') {
    return fallback;
  }
  const parsed = Number(value);
  if (!Number.isSafeInteger(parsed) || parsed < 0) {
    throw new Error(`${name} must be a non-negative integer, got "${value}".`);
  }
  return parsed;
}

function pickFromRight(chain: readonly string[], hops: number): string {
  // A chain shorter than the configured hops means fewer proxies were in the path; its leftmost
  // entry was still written by a trusted hop.
  return chain[Math.max(0, chain.length - 1 - hops)];
}

function headerList(value: string | string[] | undefined): string[] {
  const values = Array.isArray(value) ? value : value === undefined ? [] : [value];
  return values
    .flatMap((entry) => entry.split(','))
    .map((entry) => entry.trim())
    .filter((entry) => entry.length > 0);
}

function firstValue(value: string | string[] | undefined): string | undefined {
  return Array.isArray(value) ? value[0] : value;
}

function normalizeAddress(address: string | undefined): string | undefined {
  if (!address) {
    return undefined;
  }
  // Dual-stack sockets report IPv4 clients as IPv4-mapped IPv6 addresses.
  return address.toLowerCase().startsWith('::ffff:') && address.includes('.')
    ? address.slice('::ffff:'.length)
    : address;
}
