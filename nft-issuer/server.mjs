import { createServer } from 'node:http';
import { chmodSync, rmSync } from 'node:fs';
import { DatabaseSync } from 'node:sqlite';
import { createHash } from 'node:crypto';
import { execute } from './issuer.mjs';
import { preserveDocumentId } from './art.mjs';

const db = new DatabaseSync('/state/testnet.sqlite');
db.exec(`PRAGMA busy_timeout=5000;
  CREATE TABLE IF NOT EXISTS links(hash TEXT PRIMARY KEY, expires INTEGER NOT NULL,
    wallet TEXT NOT NULL, confirmed INTEGER NOT NULL DEFAULT 0)`);
const now = () => Math.floor(Date.now() / 1000);

function socket(path, handle) {
  rmSync(path, { force: true });
  createServer(async (req, res) => {
    res.setHeader('Content-Type', 'application/json');
    try {
      if (req.method !== 'POST') throw Error('POST required');
      req.setEncoding('utf8');
      let data = '';
      for await (const chunk of req) {
        data += chunk;
        if (data.length > 32768) throw Error('Request too large');
      }
      const result = await handle(req.url.slice(1), JSON.parse(data, preserveDocumentId));
      res.end(JSON.stringify(result));
    } catch {
      res.writeHead(400).end('{"error":"GIFT_ISSUER_REQUEST_FAILED"}');
    }
  }).listen(path, () => chmodSync(path, 0o666));
}

// Only the read-only metadata site sees this socket. It cannot create links,
// change their destination, read the key, or request a transaction.
socket('/public/confirmation.sock', (action, { token }) => {
  if (!/^[a-f0-9]{64}$/.test(token)) throw Error('Bad token');
  const hash = createHash('sha256').update(token).digest('hex');
  if (action === 'preview') {
    const row = db.prepare('SELECT wallet FROM links WHERE hash=? AND expires>? AND confirmed=0').get(hash, now());
    if (row) return row;
  }
  if (action === 'confirm' && db.prepare('UPDATE links SET confirmed=1 WHERE hash=? AND expires>? AND confirmed=0')
    .run(hash, now()).changes === 1) return { confirmed: true };
  throw Error('Unknown or expired');
});

let queue = Promise.resolve();
socket('/rpc/issuer.sock', (action, { giftId, num, wallet, operation, title, hash, expires, provenance, attributes, slug }) => {
  if (action === 'health') return { network: process.env.TESTGRAM_GIFT_ISSUER_NETWORK || 'testnet' };
  if (action === 'link') {
    if (!/^[a-f0-9]{64}$/.test(hash) || !Number.isSafeInteger(expires) ||
        expires <= now() || expires > now() + 610 || !/^[\w-]{48}$/.test(wallet)) throw Error('Invalid link');
    db.prepare('DELETE FROM links WHERE expires<=?').run(now());
    db.prepare('INSERT INTO links(hash,expires,wallet) VALUES(?,?,?)').run(hash, expires, wallet);
    return { expires };
  }
  if (action === 'confirmed') {
    const row = db.prepare('SELECT confirmed FROM links WHERE hash=? AND expires>?').get(hash, now());
    return { confirmed: row?.confirmed === 1 };
  }
  if (!['owned', 'withdraw', 'deposit', 'receipt'].includes(action)) throw Error('Unknown operation');
  const call = queue.then(() => execute(action, giftId, num, wallet, operation, title, provenance, attributes, slug));
  queue = call.then(result => {
    console.log(JSON.stringify({ action, giftId, num, collection: result.collection,
      item: result.item, tx: result.chain?.tx || result.tx }));
  }, error => {
    console.error(JSON.stringify({ action, giftId, num, failure: error.name,
      reason: error instanceof SyntaxError ? 'Invalid configuration' : error.message.slice(0, 150) }));
  });
  return call;
});
