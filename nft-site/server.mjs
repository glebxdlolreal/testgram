import { createReadStream, readFileSync } from 'node:fs';
import { createServer, request } from 'node:http';
import { join, normalize } from 'node:path';

const root = process.env.NFT_DATA_ROOT || '/data';
const page = readFileSync(new URL('withdraw.html', import.meta.url));
const externalLink = process.env.TESTGRAM_GIFT_ISSUER_EXTERNAL_LINK || 'https://testgramfragment.xie.su';
const port = Number(process.env.PORT || 8080);

function safeFile(prefix, value, suffix) {
  if (!/^[A-Za-z0-9._-]{1,160}$/.test(value)) return null;
  const file = normalize(join(root, prefix, value + suffix));
  return file.startsWith(join(root, prefix) + '/') ? file : null;
}

function sendJson(res, status, body) {
  res.writeHead(status, { 'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-store' });
  res.end(JSON.stringify(body));
}

function serveFile(req, res, file, contentType, cache = 'public, max-age=31536000, immutable') {
  const stream = createReadStream(file);
  stream.on('error', () => res.headersSent ? res.destroy() : sendJson(res, 404, { error: 'metadata_not_found' }));
  res.on('close', () => stream.destroy());
  stream.on('open', () => {
    // Explorers fetch the public Lottie JSON from their own origin.
    res.writeHead(200, {
      'content-type': contentType,
      'cache-control': cache,
      'access-control-allow-origin': '*',
    });
    if (req.method === 'HEAD') res.end();
    else stream.pipe(res);
  });
}

export const site = createServer((req, res) => {
  const pathname = req.url.split('?')[0];
  if (req.method === 'POST' && /^\/withdraw\/(preview|confirm)$/.test(pathname)) {
    if (req.headers['content-type'] !== 'application/json' ||
        req.headers.origin !== process.env.PUBLIC_ORIGIN) return sendJson(res, 403, {});
    const upstream = request({ socketPath: '/public/confirmation.sock', method: 'POST',
      path: pathname.slice('/withdraw'.length), timeout: 5000 }, reply => {
      res.writeHead(reply.statusCode, { 'content-type': 'application/json', 'cache-control': 'no-store' });
      reply.pipe(res);
    });
    upstream.on('timeout', () => upstream.destroy());
    upstream.on('error', () => res.headersSent ? res.destroy() : sendJson(res, 503, {}));
    return req.pipe(upstream);
  }
  if (!['GET', 'HEAD'].includes(req.method)) return sendJson(res, 405, { error: 'method_not_allowed' });
  if (pathname === '/withdraw') {
    res.writeHead(200, { 'content-type': 'text/html; charset=utf-8', 'cache-control': 'no-store',
      'content-security-policy': "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'" });
    return res.end(page);
  }
  if (pathname === '/') {
    return sendJson(res, 200, {
      name: 'Testgram NFT metadata',
      network: process.env.TESTGRAM_GIFT_ISSUER_NETWORK || 'testnet',
      external_link: externalLink,
    });
  }
  const gift = pathname.match(/^\/gift\/([^/]+?)\.(lottie\.json|json|webp|tgs)$/);
  const collection = pathname.match(/^\/gift\/collection\/([^/]+)\.(json|webp)$/);
  if (gift || collection) {
    const match = gift || collection;
    const name = match[1];
    if (name.length > 100 || !/^[A-Za-z0-9]+(?:-[A-Za-z0-9]+)*$/.test(name))
      return sendJson(res, 404, { error: 'metadata_not_found' });
    const extension = match[2];
    const file = collection
      ? safeFile('gifts/collection', name, '.' + extension)
      : safeFile('gifts', name, '.' + extension);
    if (!file) return sendJson(res, 404, { error: 'metadata_not_found' });
    const contentType = extension === 'webp' ? 'image/webp'
      : extension === 'tgs' ? 'application/x-tgsticker'
      : 'application/json; charset=utf-8';
    return serveFile(req, res, file, contentType);
  }
  const metadata = pathname.match(/^\/metadata\/([^/]+)\.json$/);
  const image = pathname.match(/^\/images\/([^/]+)(\.png)$/);
  const file = metadata ? safeFile('metadata', metadata[1], '.json') : image && safeFile('images', image[1], image[2]);
  if (!file) return sendJson(res, 404, { error: 'metadata_not_found' });
  return serveFile(req, res, file, metadata ? 'application/json; charset=utf-8' : 'image/png', 'public, max-age=300');
}).listen(port, '0.0.0.0');
