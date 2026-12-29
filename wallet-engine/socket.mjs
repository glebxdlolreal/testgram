import http from 'node:http';
import { chmodSync, rmSync } from 'node:fs';

export const path = name => (process.env.SOCKET_DIR || (name === 'engine' || process.env.DC
  ? '/run/testgram' : '/run/' + name)) + '/' + name + '.sock';
export function fail(error = 'WALLET_DATA_INVALID', status = 400) {
  throw Object.assign(new Error(), { rpc: error, status });
}
export function listen(name, routes) {
  const socket = path(name);
  rmSync(socket, { force: true });
  const server = http.createServer(async (req, res) => {
    res.setHeader('Content-Type', 'application/json');
    try {
      const op = req.url.slice(1);
      if (req.method !== 'POST' || !Object.hasOwn(routes, op)) fail();
      let data = '';
      for await (const chunk of req.setEncoding('utf8')) {
        data += chunk;
        if (data.length > 1048576) fail();
      }
      res.end(JSON.stringify(await routes[op](JSON.parse(data))));
    } catch (err) {
      res.writeHead(err.status || 400);
      res.end(JSON.stringify({ error: err.rpc || 'WALLET_DATA_INVALID' }));
    }
  });
  server.listen(socket, () => chmodSync(socket, 0o660));
  return server;
}

export function holder(dc, op, input) {
  if (![1, 2, 3].includes(dc)) fail();
  return new Promise((resolve, reject) => {
    const req = http.request({ socketPath: path('dc' + dc), path: '/' + op, method: 'POST',
      signal: AbortSignal.timeout(4000) }, async response => {
      try {
        let data = '';
        for await (const chunk of response) data += chunk;
        if (response.statusCode !== 200) fail('WALLET_BACKUP_INVALID');
        resolve(JSON.parse(data));
      } catch (error) { reject(error); }
    });
    req.on('error', reject);
    req.end(JSON.stringify(input));
  });
}
