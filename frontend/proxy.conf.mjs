/**
 * Dev-server proxy for `ng serve`.
 *
 * The Express proxy in `src/server.ts` only runs when the built SSR server calls
 * `app.listen()`. Under `ng serve` Angular imports the exported request handler instead, so
 * that file's `server.on('upgrade')` hook never attaches and a WebSocket handshake to
 * `/api/hubs/...` is left hanging — which strands the realtime hub in "connecting".
 *
 * `ws: true` gives the dev server its own upgrade handling, so the SignalR hub works the same
 * way in development as it does behind the built server.
 *
 * The Compose stack serves the app through this proxy and the backend trusts its forwarding
 * headers, so it applies the same rule as `src/proxy-forwarding.ts`: drop whatever forwarding
 * headers the client sent and report the socket's own address and scheme instead.
 */
const target = process.env['API_PROXY_TARGET'] || 'http://localhost:8090';

const forwardingHeaders = new Set(['forwarded', 'x-real-ip', 'x-client-ip', 'true-client-ip']);

function rewriteForwardingHeaders(proxyReq, req) {
  for (const name of proxyReq.getHeaderNames()) {
    if (name.startsWith('x-forwarded-') || forwardingHeaders.has(name)) {
      proxyReq.removeHeader(name);
    }
  }

  const rawAddress = req.socket.remoteAddress;
  if (!rawAddress) {
    return;
  }

  const address =
    rawAddress.toLowerCase().startsWith('::ffff:') && rawAddress.includes('.')
      ? rawAddress.slice('::ffff:'.length)
      : rawAddress;
  proxyReq.setHeader('x-forwarded-for', address);
  proxyReq.setHeader('x-forwarded-proto', req.socket.encrypted ? 'https' : 'http');
  if (req.headers.host) {
    proxyReq.setHeader('x-forwarded-host', req.headers.host);
  }
}

export default {
  '/api': {
    target,
    secure: false,
    changeOrigin: true,
    ws: true,
    configure: (proxy) => {
      proxy.on('proxyReq', rewriteForwardingHeaders);
      proxy.on('proxyReqWs', rewriteForwardingHeaders);
    },
  },
};
