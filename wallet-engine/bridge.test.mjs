import test from 'node:test';
import assert from 'node:assert/strict';
import { Readable } from 'node:stream';
import { once } from 'node:events';
import { randomBytes } from 'node:crypto';
import https from 'node:https';
import sodium from 'libsodium-wrappers';
import { Address } from '@ton/core';

process.env.BRIDGE_DB = ':memory:';
process.env.PORT = '0';
const { connect, startBridge } = await import('./bridge.mjs');

test('TON Connect binds a challenge to the authorization and a claim to the Telegram message', async t => {
  const server = startBridge();
  t.after(() => { server.close(); server.closeAllConnections(); });
  await once(server, 'listening');
  const host = 'http://127.0.0.1:' + server.address().port;
  t.mock.method(https, 'get', (url, options, callback) => {
    const response = Readable.from([JSON.stringify({ name: 'Example', url: url.origin })]);
    response.statusCode = 200;
    callback(response);
    return response;
  });
  const dappClientId = randomBytes(32).toString('hex');
  const args = { generation: 'original', authorization: 'first', data: {
    dappClientId, manifestUrl: 'https://1.1.1.1/tonconnect-manifest.json'
  } };
  const wallet = sodium.crypto_box_keypair();
  const clientId = Buffer.from(wallet.publicKey).toString('hex');
  const { id: sessionId } = await connect.createSession(args);
  const request = data => ({ ...args, data: { sessionId, ...data } });
  function answer() {
    const box = Buffer.from(connect.registerKey(request({ clientId })).challenge, 'base64');
    return Buffer.from(sodium.crypto_box_open_easy(box.subarray(56), box.subarray(32, 56),
      box.subarray(0, 32), wallet.privateKey)).toString('base64');
  }
  const body = randomBytes(96).toString('base64');
  const submission = request({ challengeAnswer: answer(), body });
  assert.throws(() => connect.submit({ ...submission, authorization: 'another' }));
  assert.equal(connect.submit(submission).status, 'open');
  assert.throws(() => connect.submit(submission));
  assert.equal(connect.sessions({ generation: 'reassigned' }).length, 0);
  const endpoint = host + '/bridge/message?client_id=' + dappClientId + '&to=' + clientId + '&ttl=60&topic=signData';
  for (let i = 0; i < 2; i++) assert.equal((await fetch(endpoint, { method: 'POST', body })).status, 200);
  const queued = connect.notifications();
  assert.equal(queued.length, 1);
  const assignment = { id: queued[0].id, msgId: 345 };
  assert.ok(connect.assign(assignment));
  assert.ok(connect.notified(assignment));
  assert.equal(connect.notifications().length, 0);
  const [item] = connect.pending(request()).requests;
  assert.equal(item.msgId, 345);
  const claim = request({ msgId: item.msgId, appRequestId: '1', challengeAnswer: answer() });
  assert.ok(connect.claim(claim));
  assert.throws(() => connect.claim(claim));
  const response = request({ msgId: item.msgId, body });
  assert.throws(() => connect.respond({ ...response, authorization: 'another' }));
  assert.ok(connect.respond(response));
  assert.throws(() => connect.respond(response));
  assert.equal((await fetch(endpoint, { method: 'POST', body })).status, 200);
  assert.equal(connect.notifications().length, 0);
  const stream = await fetch(host + '/bridge/events?client_id=' + dappClientId);
  const reader = stream.body.getReader();
  const result = new TextDecoder().decode((await reader.read()).value);
  assert.ok(result.includes(clientId) && result.includes(body));
  await reader.cancel();
  assert.equal(connect.close(request()).status, 'closed');
  assert.equal((await fetch(endpoint, { method: 'POST', body })).status, 400);
});

test('confirmation links require a checksummed testnet address, including bounceable input', async t => {
  const server = startBridge();
  t.after(() => { server.close(); server.closeAllConnections(); });
  await once(server, 'listening');
  const address = new Address(0, randomBytes(32));
  const url = 'http://127.0.0.1:' + server.address().port + '/confirm?amount=100000000&address=';
  assert.equal((await fetch(url + address.toString())).status, 400);
  const response = await fetch(url + address.toString({ testOnly: true }));
  assert.ok((await response.text()).includes('ton://transfer/' + address.toString({ testOnly: true, bounceable: false })));
});

test('OAuth requires a signature over the correct dApp, challenge and wallet, and cannot be replayed', async t => {
  const { createHash } = await import('node:crypto');
  const { keyPairFromSeed, sign } = await import('@ton/crypto');
  const { beginCell } = await import('@ton/core');
  const wallet = keyPairFromSeed(randomBytes(32));
  const client = sodium.crypto_box_keypair();
  const domain = '1.1.1.1';
  const dappClientId = randomBytes(32).toString('hex');
  const address = new Address(0, randomBytes(32));
  const args = { generation: 'test-oauth', authorization: 'test-device', address: address.toRawString(),
    publicKey: wallet.publicKey.toString('base64') };
  t.mock.method(https, 'get', (url, options, callback) => {
    const response = Readable.from([JSON.stringify({ name: 'OAuth', url: url.origin })]);
    response.statusCode = 200;
    callback(response);
    return response;
  });
  t.mock.method(globalThis, 'fetch', async () => Response.json({
    balance: '200000000', status: 'active', code: 'te6ccgEBAQEAGgAAMP8AIJgh10mDCLnyQN+Ahfgz0O0eIO1T2Q==',
    data: beginCell().storeUint(0, 8).storeUint(3, 32).storeUint(0x7fff7ffd, 32)
      .storeBuffer(wallet.publicKey).endCell().toBoc().toString('base64')
  }));
  const { id: sessionId } = await connect.createSession({ ...args, data: {
    dappClientId, manifestUrl: 'https://' + domain + '/tonconnect-manifest.json', oauth: true
  } });
  const resumed = await connect.createSession({ ...args, data: {
    dappClientId, manifestUrl: 'https://' + domain + '/tonconnect-manifest.json'
  } });
  assert.equal(resumed.id, sessionId);
  const { challenge } = connect.registerKey({ ...args, data: {
    sessionId, clientId: Buffer.from(client.publicKey).toString('hex')
  } });
  const box = Buffer.from(challenge, 'base64');
  const challengeAnswer = Buffer.from(sodium.crypto_box_open_easy(box.subarray(56), box.subarray(32, 56),
    box.subarray(0, 32), client.privateKey)).toString('base64');
  const timestamp = Math.floor(Date.now() / 1000);
  const payload = 'tc-login:123:' + dappClientId + ':' + sessionId;
  const time = Buffer.alloc(8);
  time.writeBigUInt64LE(BigInt(timestamp));
  const hash = createHash('sha256').update('ton-proof-item-v2/').update(Buffer.alloc(4)).update(address.hash)
    .update(Buffer.from([domain.length, 0, 0, 0])).update(domain).update(time).update(payload).digest();
  const digest = createHash('sha256').update(Buffer.from([255, 255])).update('ton-connect').update(hash).digest();
  const data = { domain, clientId: dappClientId, payload, sessionId, challengeAnswer, timestamp,
    signature: sign(digest, wallet.secretKey).toString('base64'), body: randomBytes(80).toString('base64') };
  await assert.rejects(connect.oauth({ ...args, data: { ...data, payload: 'wrong' } }));
  await assert.rejects(connect.oauth({ ...args, data: { ...data, signature: randomBytes(64).toString('base64') } }));
  assert.equal((await connect.oauth({ ...args, data })).status, 'open');
  await assert.rejects(connect.oauth({ ...args, data }));
  assert.ok(connect.revoke(args));
  assert.throws(() => connect.pending({ ...args, data }));
});
