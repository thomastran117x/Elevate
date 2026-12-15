import {
  AngularNodeAppEngine,
  createNodeRequestHandler,
  isMainModule,
  writeResponseToNodeResponse,
} from '@angular/ssr/node';
import express from 'express';
import { type IncomingMessage, request as httpRequest } from 'node:http';
import { request as httpsRequest } from 'node:https';
import { join } from 'node:path';
import type { Duplex } from 'node:stream';
import { Readable } from 'node:stream';
import type { TLSSocket } from 'node:tls';

import {
  buildForwardedHeaders,
  declaredLengthExceeds,
  isForwardingHeader,
  parseMaxBodyBytes,
  parseTrustedHops,
} from './proxy-forwarding';

const browserDistFolder = join(import.meta.dirname, '../browser');
const apiProxyTarget = process.env['API_PROXY_TARGET'] || 'http://localhost:8090';
const trustedProxyHops = parseTrustedHops(process.env['SSR_TRUSTED_PROXY_HOPS']);
const maxProxyBodyBytes = parseMaxBodyBytes(process.env['API_PROXY_MAX_BODY_BYTES']);
const hopByHopHeaders = new Set([
  'connection',
  'content-length',
  'keep-alive',
  'proxy-authenticate',
  'proxy-authorization',
  'te',
  'trailer',
  'transfer-encoding',
  'upgrade',
]);

const app = express();
const angularApp = new AngularNodeAppEngine();

class PayloadTooLargeError extends Error {}

async function readRequestBody(req: express.Request): Promise<Uint8Array | undefined> {
  if (req.method === 'GET' || req.method === 'HEAD') {
    return undefined;
  }

  if (declaredLengthExceeds(req.headers['content-length'], maxProxyBodyBytes)) {
    throw new PayloadTooLargeError();
  }

  const chunks: Buffer[] = [];
  let received = 0;

  for await (const chunk of req) {
    const buffer = Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk);
    received += buffer.length;
    // Chunked bodies declare no length; stop reading as soon as the cap is crossed.
    if (received > maxProxyBodyBytes) {
      throw new PayloadTooLargeError();
    }
    chunks.push(buffer);
  }

  if (chunks.length === 0) {
    return undefined;
  }

  return new Uint8Array(Buffer.concat(chunks));
}

function forwardedHeadersFor(req: IncomingMessage): Record<string, string> {
  return buildForwardedHeaders(req.headers, {
    remoteAddress: req.socket.remoteAddress,
    encrypted: (req.socket as TLSSocket).encrypted === true,
    trustedHops: trustedProxyHops,
  });
}

/**
 * Copies the client's headers for the API request, minus hop-by-hop and forwarding headers,
 * and adds this proxy's own `X-Forwarded-*` values.
 */
function upstreamHeaders(req: IncomingMessage): Record<string, string> {
  const headers: Record<string, string> = {};

  for (const [key, value] of Object.entries(req.headers)) {
    const lower = key.toLowerCase();
    if (!value || hopByHopHeaders.has(lower) || lower === 'host' || isForwardingHeader(lower)) {
      continue;
    }

    headers[lower] = Array.isArray(value) ? value.join(', ') : value;
  }

  return {
    ...headers,
    ...forwardedHeadersFor(req),
  };
}

app.use('/api', async (req, res) => {
  const targetUrl = new URL(req.originalUrl, apiProxyTarget);
  const headers = new Headers(upstreamHeaders(req));
  const controller = new AbortController();
  const abortUpstream = () => controller.abort();
  res.once('close', abortUpstream);
  res.once('finish', () => res.removeListener('close', abortUpstream));

  try {
    const body = await readRequestBody(req);
    const upstream = await fetch(targetUrl, {
      method: req.method,
      headers,
      body: body as unknown as BodyInit | undefined,
      redirect: 'manual',
      signal: controller.signal,
    });

    const setCookies = upstream.headers.getSetCookie();
    if (setCookies.length > 0) {
      res.setHeader('set-cookie', setCookies);
    }

    upstream.headers.forEach((value, key) => {
      if (key.toLowerCase() === 'set-cookie' || hopByHopHeaders.has(key.toLowerCase())) {
        return;
      }

      res.setHeader(key, value);
    });

    res.status(upstream.status);

    if (!upstream.body) {
      res.end();
      return;
    }

    const upstreamBody = Readable.fromWeb(upstream.body as any);
    upstreamBody.once('error', (error) => {
      if (!controller.signal.aborted && !res.destroyed) {
        res.destroy(error);
      }
    });
    res.once('close', () => upstreamBody.destroy());
    upstreamBody.pipe(res);
  } catch (error) {
    if (error instanceof PayloadTooLargeError) {
      // Close the connection rather than drain a body we refuse to read.
      res
        .set('connection', 'close')
        .status(413)
        .json({
          success: false,
          message: `Request body exceeds the ${maxProxyBodyBytes}-byte proxy limit.`,
        });
      return;
    }
    if (controller.signal.aborted || res.destroyed) {
      return;
    }
    const message = error instanceof Error ? error.message : 'Unknown proxy error';
    res.status(502).json({
      success: false,
      message: `API proxy request failed: ${message}`,
    });
  }
});

app.use(
  express.static(browserDistFolder, {
    maxAge: '1y',
    index: false,
    redirect: false,
  }),
);

app.use((req, res, next) => {
  angularApp
    .handle(req)
    .then((response) => (response ? writeResponseToNodeResponse(response, res) : next()))
    .catch(next);
});

/**
 * Tunnels a WebSocket upgrade through to the API.
 *
 * The `/api` handler above cannot carry this: it proxies with `fetch`, and `upgrade` and
 * `connection` are stripped as hop-by-hop headers. Without this, SignalR would fall back to
 * long polling whenever the browser reaches the backend through this server (Docker and
 * Kubernetes both do).
 */
function proxyWebSocketUpgrade(req: express.Request, socket: Duplex, head: Buffer): void {
  const target = new URL(req.url ?? '/', apiProxyTarget);

  // node:http throws ERR_INVALID_PROTOCOL synchronously on an https target, and this runs
  // inside the 'upgrade' listener where that would take the process down.
  const secure = target.protocol === 'https:';
  const request = secure ? httpsRequest : httpRequest;

  const upstream = request({
    protocol: target.protocol,
    hostname: target.hostname,
    port: target.port || (secure ? 443 : 80),
    path: target.pathname + target.search,
    method: 'GET',
    // Keep the upgrade handshake headers (`upgrade`, `connection`, `sec-websocket-*`), but drop
    // any forwarding header the client supplied and add this proxy's own.
    headers: {
      ...Object.fromEntries(
        Object.entries(req.headers).filter(([key]) => !isForwardingHeader(key)),
      ),
      ...forwardedHeadersFor(req),
      host: target.host,
    },
  });

  const destroyBoth = (): void => {
    socket.destroy();
    upstream.destroy();
  };

  upstream.on('upgrade', (upstreamRes, upstreamSocket, upstreamHead) => {
    const headers = Object.entries(upstreamRes.headers)
      .map(([key, value]) => `${key}: ${Array.isArray(value) ? value.join(', ') : value}`)
      .join('\r\n');

    socket.write(
      `HTTP/1.1 101 ${upstreamRes.statusMessage ?? 'Switching Protocols'}\r\n${headers}\r\n\r\n`,
    );

    if (upstreamHead?.length) upstreamSocket.unshift(upstreamHead);

    upstreamSocket.on('error', destroyBoth);
    socket.on('error', destroyBoth);
    upstreamSocket.pipe(socket).pipe(upstreamSocket);
  });

  // The backend answered with a normal response, i.e. it refused the upgrade.
  upstream.on('response', destroyBoth);
  upstream.on('error', destroyBoth);
  socket.on('error', destroyBoth);

  // Bytes already read past the request headers belong to the client stream; put them
  // back so the pipe set up on upgrade forwards them.
  if (head?.length) socket.unshift(head);
  upstream.end();
}

if (isMainModule(import.meta.url) || process.env['pm_id']) {
  const port = process.env['PORT'] || 3090;
  const server = app.listen(port, (error) => {
    if (error) {
      throw error;
    }

    console.log(`Node Express server listening on http://localhost:${port}`);
    console.log(`Proxying /api requests to ${apiProxyTarget}`);
  });

  server.on('upgrade', (req, socket, head) => {
    if (!req.url?.startsWith('/api/')) {
      socket.destroy();
      return;
    }

    try {
      proxyWebSocketUpgrade(req as express.Request, socket, head);
    } catch (error) {
      // Nothing has attached an error handler this early, so a synchronous throw here would
      // otherwise take the whole SSR process down on a single bad handshake.
      console.error('WebSocket proxy failed:', error);
      socket.destroy();
    }
  });
}

export const reqHandler = createNodeRequestHandler(app);
