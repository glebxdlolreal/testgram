import http from 'node:http';
import https from 'node:https';
import { lookup } from 'node:dns/promises';
import { Address } from '@ton/core';
import { randomBytes, createHash, timingSafeEqual } from 'node:crypto';
import { DatabaseSync } from 'node:sqlite';
import ipaddr from 'ipaddr.js';
import sodium from 'libsodium-wrappers';
import WebSocket, { WebSocketServer } from 'ws';
import { domain, now, proof, proxy, testnet, toncenterHost } from './chain.mjs';
import { fail } from './socket.mjs';
import { subscribe } from './stream.mjs';

await sodium.ready;
const db = new DatabaseSync(process.env.BRIDGE_DB || '/state/bridge.db');
db.exec(`CREATE TABLE IF NOT EXISTS sessions(id TEXT PRIMARY KEY, owner TEXT, dapp TEXT, client TEXT UNIQUE, data TEXT);
CREATE TABLE IF NOT EXISTS events(id INTEGER PRIMARY KEY AUTOINCREMENT, recipient TEXT, body TEXT, expires INTEGER);
CREATE TABLE IF NOT EXISTS requests(id INTEGER PRIMARY KEY AUTOINCREMENT, session TEXT, body TEXT, topic TEXT,
 trace TEXT, expires INTEGER, claim TEXT, appId TEXT, msgId INTEGER, notified INTEGER DEFAULT 0,
 UNIQUE(session, msgId), UNIQUE(session, appId), UNIQUE(session,body));`);
const key = s => typeof s === 'string' && /^[a-f0-9]{64}$/i.test(s);
const id = () => {
  const value = (randomBytes(8).readBigUInt64BE() >> 1n) || 1n;
  return (testnet ? value : -value).toString();
};
const b64 = bytes => Buffer.from(bytes).toString('base64');
const validBody = body => typeof body === 'string' && body.length <= 131072 && Buffer.from(body, 'base64').length >= 40;
const prefix = testnet ? '' : '/mainnet';
const sockets = new Map();
const tickets = new Map();

async function manifest(input) {
  const url = new URL(input);
  if (url.protocol !== 'https:' || url.username || url.password || url.port || input.length > 2048) fail();
  const host = await lookup(url.hostname, { family: 4 });
  if (ipaddr.parse(host.address).range() !== 'unicast') fail();
  const response = await new Promise((resolve, reject) => {
    https.get(url, { agent: false, signal: AbortSignal.timeout(4000),
      lookup: (_, options, cb) => options.all ? cb(null, [host]) : cb(null, host.address, 4) }, resolve).on('error', reject);
  });
  if (response.statusCode !== 200) { response.destroy(); fail('TONCONNECT_MANIFEST_INVALID'); }
  let text = '';
  for await (const chunk of response.setEncoding('utf8')) {
    text += chunk;
    if (text.length > 65536) fail();
  }
  const m = JSON.parse(text);
  if (new URL(m.url).origin !== url.origin || typeof m.name !== 'string' || !m.name || m.name.length > 128) fail();
  return { name: m.name, url: m.url };
}

function save(s) {
  db.prepare(`INSERT INTO sessions VALUES (?,?,?,?,?) ON CONFLICT(id)
    DO UPDATE SET data=excluded.data,client=excluded.client`)
    .run(s.id, s.owner, s.dappClientId, s.clientId || null, JSON.stringify(s));
  return s;
}
function get({ generation, data }) {
  const row = data.sessionId
    ? db.prepare('SELECT data FROM sessions WHERE owner=? AND id=?').get(generation, data.sessionId)
    : db.prepare('SELECT data FROM sessions WHERE owner=? AND dapp=? ORDER BY rowid DESC LIMIT 1').get(generation, data.dappClientId);
  if (!row) fail('TONCONNECT_SESSION_INVALID');
  const s = JSON.parse(row.data);
  if (s.status === 'pending' && s.date + 600 < now()) fail('TONCONNECT_SESSION_EXPIRED');
  return s;
}
function next(s) {
  s.eventId = Math.max(s.eventId + 1, now());
  save(s);
  return { eventId: s.eventId };
}
function challenge(s, args) {
  const answer = Buffer.from(args.data.challengeAnswer || '', 'base64');
  if (!s.answer || answer.length !== 32 || s.expires < now() || args.authorization !== s.authorization ||
      !timingSafeEqual(createHash('sha256').update(answer).digest(), Buffer.from(s.answer, 'base64'))) fail('TONCONNECT_CHALLENGE_INVALID');
  delete s.answer;
  save(s);
}
function deliver(s, data) {
  if (!s.clientId || !validBody(data.body)) fail();
  const payload = JSON.stringify({ from: s.clientId, message: data.body, trace_id: data.traceId });
  const result = db.prepare('INSERT INTO events(recipient,body,expires) VALUES(?,?,?)')
    .run(s.dappClientId, payload, now() + 300);
  sockets.get(s.dappClientId)?.write(`id: ${result.lastInsertRowid}\ndata: ${payload}\n\n`);
}
function submit(args, oauth = false) {
  const s = get(args);
  if (s.status !== 'pending' || !!s.oauth !== oauth) fail();
  challenge(s, args);
  deliver(s, args.data);
  s.status = args.data.error ? 'closed' : 'open';
  return save(s);
}

export const connect = {
  async createSession(args) {
    const { dappClientId, manifestUrl, oauth } = args.data;
    if (!key(dappClientId)) fail();
    const info = await manifest(manifestUrl);
    const row = db.prepare('SELECT data FROM sessions WHERE owner=? AND dapp=? ORDER BY rowid DESC LIMIT 1')
      .get(args.generation, dappClientId);
    if (row) {
      const s = JSON.parse(row.data);
      if (s.status === 'pending' && s.date + 600 >= now()) {
        // Android calls createSession again without an OAuth flag to obtain the reserved nonce.
        if (s.manifestUrl !== manifestUrl || (oauth && !s.oauth)) fail();
        return s;
      }
    }
    return save({ id: id(), owner: args.generation, dappClientId, manifestUrl, manifest: info, oauth,
      nonce: b64(randomBytes(32)), date: now(), eventId: 0, status: 'pending' });
  },
  sessions: args => db.prepare('SELECT data FROM sessions WHERE owner=? ORDER BY rowid DESC').all(args.generation)
    .map(x => JSON.parse(x.data)).filter(s => s.status === 'open'),
  revoke({ generation }) {
    db.prepare('DELETE FROM requests WHERE session IN (SELECT id FROM sessions WHERE owner=?)').run(generation);
    db.prepare('DELETE FROM sessions WHERE owner=?').run(generation);
    return true;
  },
  notifications() {
    return db.prepare(`SELECT r.id,r.session,r.msgId,r.expires,r.topic,r.trace,s.owner,
      json_extract(s.data,'$.manifest.name') AS name FROM requests r JOIN sessions s ON s.id=r.session
      WHERE r.expires>? AND r.notified=0 AND r.claim IS NULL ORDER BY r.id LIMIT 50`).all(now());
  },
  assign({ id, msgId }) {
    return db.prepare('UPDATE requests SET msgId=? WHERE id=? AND msgId IS NULL AND expires>?')
      .run(msgId, id, now()).changes === 1;
  },
  notified({ id, msgId }) {
    return db.prepare('UPDATE requests SET notified=1 WHERE id=? AND msgId=?').run(id, msgId).changes === 1;
  },
  pending(args) {
    const s = get(args);
    const requests = db.prepare('SELECT msgId,body,topic,trace AS traceId,expires FROM requests WHERE session=? AND msgId IS NOT NULL AND claim IS NULL AND expires>? ORDER BY id')
      .all(s.id, now());
    return { ...s, requests };
  },
  next: args => next(get(args)),
  registerKey(args) {
    const s = get(args);
    const client = args.data.clientId;
    if (!key(client) || (s.clientId && s.clientId !== client) || s.status === 'closed') fail();
    s.clientId = client;
    const pair = sodium.crypto_box_keypair(), nonce = randomBytes(24), answer = randomBytes(32);
    const box = sodium.crypto_box_easy(answer, nonce, Buffer.from(client, 'hex'), pair.privateKey);
    sodium.memzero(pair.privateKey);
    s.answer = createHash('sha256').update(answer).digest('base64');
    answer.fill(0);
    s.authorization = args.authorization;
    s.expires = now() + 120;
    return { ...next(s), challenge: b64(Buffer.concat([pair.publicKey, nonce, box])) };
  },
  submit,
  async oauth(args) {
    const s = get(args);
    if (!s.oauth || s.status !== 'pending' || args.data.clientId !== s.dappClientId || new URL(s.manifestUrl).hostname !== args.data.domain) fail();
    await proof({ ...args, ...args.data }, args.data.domain);
    return submit(args, true);
  },
  claim(args) {
    const s = get(args);
    if (s.status !== 'open') fail();
    challenge(s, args);
    const { msgId, appRequestId } = args.data;
    if (!appRequestId || appRequestId.length > 256) fail();
    const change = db.prepare('UPDATE requests SET claim=?,appId=? WHERE msgId=? AND session=? AND expires>? AND claim IS NULL')
      .run(args.authorization, appRequestId, msgId, s.id, now());
    if (!change.changes) fail('TONCONNECT_REQUEST_ALREADY_CLAIMED');
    return true;
  },
  respond(args) {
    const s = get(args);
    if (s.status !== 'open' || !validBody(args.data.body)) fail();
    // Keep the ciphertext uniqueness constraint until expiry, including after a reply.
    const change = db.prepare("UPDATE requests SET claim='answered' WHERE msgId=? AND session=? AND claim=? AND expires>?")
      .run(args.data.msgId, s.id, args.authorization, now());
    if (!change.changes) fail('TONCONNECT_REQUEST_INVALID');
    deliver(s, args.data);
    return true;
  },
  close(args) {
    const s = get(args);
    if (s.status === 'closed') fail();
    if (args.data.body) deliver(s, args.data);
    s.status = 'closed';
    db.prepare('DELETE FROM requests WHERE session=?').run(s.id);
    return save(s);
  }
};

export function stream() {
  const ticket = randomBytes(32).toString('hex'), expires = now() + 300;
  tickets.set(ticket, expires);
  return { url: 'wss://' + domain + prefix + '/stream/' + ticket, expires };
}

async function handle(req, res) {
  const url = new URL(req.url, 'https://' + domain);
  const params = Object.fromEntries(url.searchParams);
  res.setHeader('Access-Control-Allow-Origin', '*');
  res.setHeader('Access-Control-Allow-Headers', 'Content-Type, Last-Event-ID');
  if (req.method === 'OPTIONS') return res.end();
  if (url.pathname === '/bridge/events' && req.method === 'GET' && key(params.client_id)) {
    const client = params.client_id;
    const last = Number(req.headers['last-event-id'] || params.last_event_id || 0);
    if (!Number.isSafeInteger(last)) fail();
    res.writeHead(200, { 'content-type': 'text/event-stream', 'cache-control': 'no-cache', 'X-Accel-Buffering': 'no' });
    sockets.get(client)?.end();
    sockets.set(client, res);
    res.write(': connected\n\n');
    const events = db.prepare('SELECT * FROM events WHERE recipient=? AND id>? AND expires>? ORDER BY id').all(client, last, now());
    for (const event of events) res.write(`id: ${event.id}\ndata: ${event.body}\n\n`);
    const timer = setInterval(() => res.write('event: heartbeat\ndata: {}\n\n'), 15000);
    res.on('close', () => {
      clearInterval(timer);
      if (sockets.get(client) === res) sockets.delete(client);
    });
    return;
  }
  let body = '';
  for await (const chunk of req.setEncoding('utf8')) {
    body += chunk;
    if (body.length > 131072) fail();
  }
  res.setHeader('content-type', 'application/json');
  if (url.pathname === '/bridge/message' && req.method === 'POST') {
    const ttl = Number(params.ttl);
    if (!key(params.client_id) || !key(params.to) || !validBody(body) || !Number.isInteger(ttl) || ttl <= 0) fail();
    const row = db.prepare('SELECT data FROM sessions WHERE client=? AND dapp=?').get(params.to, params.client_id);
    if (!row || JSON.parse(row.data).status !== 'open') fail();
    if (params.topic?.length > 128 || params.trace_id?.length > 128) fail();
    const session = JSON.parse(row.data);
    db.prepare('INSERT OR IGNORE INTO requests(session,body,topic,trace,expires) VALUES (?,?,?,?,?)')
      .run(session.id, body, params.topic || null, params.trace_id || null, now() + Math.min(ttl, 300));
    return res.end(JSON.stringify({ statusCode: 200, message: 'OK' }));
  }
  if (url.pathname.startsWith('/api/') && ['GET', 'POST'].includes(req.method)) {
    const data = await proxy({ endpoint: url.pathname, query: url.search, post: req.method === 'POST', payload: body }, true);
    return res.end(JSON.stringify(data));
  }
  if (testnet && url.pathname === '/confirm' && req.method === 'GET') {
    const parsed = Address.parseFriendly(params.address);
    if (!parsed.isTestOnly || parsed.address.workChain !== 0 || !/^[1-9][0-9]{0,17}$/.test(params.amount)) fail();
    const address = parsed.address.toString({ testOnly: true, bounceable: false });
    res.setHeader('content-type', 'text/html; charset=utf-8');
    res.setHeader('Content-Security-Policy', "default-src 'none'; base-uri 'none'; frame-ancestors 'none'");
    return res.end(`<!doctype html><title>Testgram TON Testnet</title><h1>Testnet only</h1>
      <p>Review ${params.amount} nanotons to ${address} in a wallet set to testnet (-3).</p>
      <a href="ton://transfer/${address}?amount=${params.amount}">Open testnet wallet to sign</a>`);
  }
  res.writeHead(404).end();
}

export function startBridge() {
  const server = http.createServer((req, res) => handle(req, res).catch(() => res.writeHead(400).end()));
  const ws = new WebSocketServer({ noServer: true, maxPayload: 65536 });
  server.on('upgrade', (req, socket, head) => {
    const token = req.url.match(/^\/stream\/([a-f0-9]{64})$/)?.[1];
    if (!(tickets.get(token) > now())) return socket.destroy();
    const expires = tickets.get(token);
    tickets.delete(token);
    ws.handleUpgrade(req, socket, head, client => {
      const expiry = setTimeout(() => client.close(1000, 'Ticket expired'), (expires - now()) * 1000);
      client.once('close', () => clearTimeout(expiry));
      if (!process.env.TONCENTER_API_KEY) return subscribe(client);
      const upstream = new WebSocket('wss://' + toncenterHost + '/api/streaming/v2/ws', {
        handshakeTimeout: 8000, headers: process.env.TONCENTER_API_KEY ? { 'X-API-Key': process.env.TONCENTER_API_KEY } : {}
      });
      const close = () => { client.terminate(); upstream.terminate(); };
      const pending = [];
      upstream.on('open', () => pending.forEach(s => upstream.send(s)));
      client.on('message', data => {
        if (upstream.readyState === WebSocket.OPEN) upstream.send(data.toString());
        else if (pending.length < 8) pending.push(data.toString());
        else close();
      });
      upstream.on('message', data => client.send(data.toString()));
      for (const peer of [client, upstream]) peer.on('close', close).on('error', close);
    });
  });
  setInterval(() => {
    for (const [ticket, expiry] of tickets) if (expiry < now()) tickets.delete(ticket);
    db.prepare('DELETE FROM requests WHERE expires<=?').run(now());
    db.prepare('DELETE FROM events WHERE expires<=?').run(now());
  }, 30000).unref();
  server.listen(Number(process.env.PORT || 8080), process.env.HOST || '127.0.0.1');
  return server;
}
