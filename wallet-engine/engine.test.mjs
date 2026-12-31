import test from 'node:test';
import assert from 'node:assert/strict';
import { pbkdf2Sync, randomBytes } from 'node:crypto';
import { spawn } from 'node:child_process';
import { existsSync, mkdtempSync, mkdirSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { setTimeout as delay } from 'node:timers/promises';
import http from 'node:http';
import sodium from 'libsodium-wrappers';
import { Address, beginCell, Cell, contractAddress, external, internal, storeMessage, storeMessageRelaxed } from '@ton/core';
import { deriveEd25519Path, keyPairFromSeed, sign } from '@ton/crypto';
import { wrap, unwrap } from './backup.mjs';
import { friendly, validate, now, proxy } from './chain.mjs';

await sodium.ready;

test('holder rejects wrong key and tampered ciphertext', () => {
  const pair = sodium.crypto_sign_keypair();
  const share = randomBytes(215);
  const data = wrap(share, pair.publicKey);
  assert.ok(unwrap(data, pair.privateKey).equals(share));
  assert.throws(() => unwrap(data, sodium.crypto_sign_keypair().privateKey));
  data[80] ^= 1;
  assert.throws(() => unwrap(data, pair.privateKey));
});

test('signed WalletTg message binds network, seqno, sender, amount and recipient', async () => {
  const pair = keyPairFromSeed(randomBytes(32));
  const address = new Address(0, randomBytes(32));
  const target = new Address(0, randomBytes(32));
  const state = { publicKey: pair.publicKey.toString('base64'), balance: '200000000', seqno: 1 };
  const args = { address: address.toRawString(), recipient: target.toRawString(), minimum: 100000000 };
  function build(network) {
    const outgoing = internal({ to: target, value: 100000000n });
    const request = beginCell().storeUint(0x63896e75, 32).storeUint(network, 32)
      .storeUint(now() + 60, 32).storeUint(1, 32).storeUint(3, 8)
      .storeRef(beginCell().store(storeMessageRelaxed(outgoing))).endCell();
    const body = beginCell().storeBuffer(sign(request.hash(), pair.secretKey)).storeSlice(request.beginParse()).endCell();
    return beginCell().store(storeMessage(external({ to: address, body }))).endCell().toBoc().toString('base64');
  }
  args.dataNormal = build(0x7fff7ffd);
  assert.equal(validate(args, state).amount, '100000000');
  assert.throws(() => validate({ ...args, recipient: args.address }, state));
  assert.throws(() => validate(args, { ...state, seqno: 2 }));
  assert.throws(() => validate(args, { ...state, balance: '100000000' }));
  assert.throws(() => validate({ ...args, dataNormal: build(0x7fff7f11) }, state));

  const previousNetwork = process.env.WALLET_NETWORK;
  let mainnet;
  try {
    process.env.WALLET_NETWORK = 'mainnet';
    mainnet = await import('./chain.mjs?test=mainnet');
  } finally {
    if (previousNetwork === undefined) delete process.env.WALLET_NETWORK;
    else process.env.WALLET_NETWORK = previousNetwork;
  }
  assert.equal(mainnet.validate({ ...args, dataNormal: build(0x7fff7f11) }, state).amount, '100000000');
  assert.throws(() => mainnet.validate(args, state), { rpc: 'WALLET_NETWORK_INVALID' });
  assert.throws(() => mainnet.friendly(friendly(address.toRawString())), { rpc: 'WALLET_NETWORK_INVALID' });
});

test('TON Center proxy only accepts known testnet paths', async () => {
  await assert.rejects(proxy({ endpoint: 'https://example.com' }));
  await assert.rejects(proxy({ endpoint: '/api/v3/transactions', query: 'api_key=invalid' }));
});

test('Android transfer previews can read seqno and the recipient key through JSON-RPC', async t => {
  const address = new Address(0, randomBytes(32)).toRawString();
  const result = { stack: [['num', '0x2a']] };
  const fetch = t.mock.method(globalThis, 'fetch', async (url, options) =>
    Response.json({ jsonrpc: '2.0', id: JSON.parse(options.body).id, result }));
  for (const method of ['seqno', 'get_public_key']) {
    const request = { jsonrpc: '2.0', id: '42', method: 'runGetMethod', params: { address, method, stack: [] } };
    const reply = await proxy({ endpoint: '/api/v2/jsonRPC', post: true, payload: JSON.stringify(request) });
    assert.deepEqual(reply, { jsonrpc: '2.0', id: '42', result });
    const [url, options] = fetch.mock.calls.at(-1).arguments;
    assert.equal(url.href, 'https://testnet.toncenter.com/api/v2/jsonRPC');
    assert.equal(options.method, 'POST');
    assert.deepEqual(JSON.parse(options.body), request);
  }
});

test('wallet JSON-RPC rejects broadcasts, batches and unsupported calls before contacting TON Center', async t => {
  const fetch = t.mock.method(globalThis, 'fetch', async () => Response.json({}));
  const params = { address: new Address(0, randomBytes(32)).toRawString(), method: 'seqno', stack: [] };
  const read = { jsonrpc: '2.0', id: '1', method: 'runGetMethod', params };
  const send = { ...read, method: 'sendBoc', params: { boc: 'invalid' } };
  const request = { endpoint: '/api/v2/jsonRPC', post: true, payload: JSON.stringify(read) };
  const invalid = { rpc: 'TONCENTER_REQUEST_INVALID' };
  for (const body of [send, [read, send], null, { ...read, params: { ...params, method: 'other' } },
    { ...read, params: { ...params, stack: [1] } }, { ...read, params: { ...params, address: 'invalid' } }]) {
    await assert.rejects(proxy({ ...request, payload: JSON.stringify(body) }), invalid);
  }
  await assert.rejects(proxy({ ...request, payload: '{' }), invalid);
  await assert.rejects(proxy({ ...request, post: false }), invalid);
  await assert.rejects(proxy({ ...request, query: 'method=sendBoc' }), invalid);
  await assert.rejects(proxy(request, true), invalid);
  assert.equal(fetch.mock.callCount(), 0);
});

test('provision, recover from three independent holders, erase and refuse re-export',
  { skip: !existsSync('bin/testgram') }, async t => {
    const dir = mkdtempSync(tmpdir() + '/testgram-engine-');
    const jobs = [];
    t.after(() => {
      for (const job of jobs) job.kill();
      rmSync(dir, { recursive: true, force: true });
    });
    const env = { ...process.env, SOCKET_DIR: dir, BRIDGE_DB: ':memory:', PORT: '0' };
    for (let dc = 1; dc <= 3; dc++) {
      const vault = dir + '/vault' + dc;
      mkdirSync(vault);
      jobs.push(spawn(process.execPath, ['holder.mjs'], { env: { ...env, DC: String(dc), VAULT_DIR: vault }, stdio: 'inherit' }));
    }
    jobs.push(spawn(process.execPath, ['server.mjs'], { env, stdio: 'inherit' }));
    const socketPath = dir + '/engine.sock';
    for (let i = 0; i < 100 && !['engine', 'dc1', 'dc2', 'dc3'].every(s => existsSync(dir + '/' + s + '.sock')); i++)
      await delay(50);
    function call(op, data = {}) {
      return new Promise((resolve, reject) => {
        http.request({ socketPath, method: 'POST', path: '/' + op }, async res => {
          let text = '';
          for await (const chunk of res) text += chunk;
          if (res.statusCode !== 200) return reject(Error('operation failed: ' + op));
          resolve(JSON.parse(text));
        }).on('error', reject).end(JSON.stringify(data));
      });
    }
    const { backup, publicKey, address } = await call('create');
    assert.ok(Address.parseFriendly(address).isTestOnly);
    assert.equal(Address.parseFriendly(address).isBounceable, false);
    assert.equal(Buffer.from(publicKey, 'base64').length, 32);
    const recipient = sodium.crypto_sign_keypair();
    const args = { backup, publicKey: Buffer.from(recipient.publicKey).toString('base64') };
    const recovered = Buffer.alloc(215);
    for (let dc = 1; dc <= 3; dc++) {
      const part = unwrap(Buffer.from(await call('export', { ...args, dc }), 'base64'), recipient.privateKey);
      for (let i = 0; i < part.length; i++) recovered[i] ^= part[i];
      part.fill(0);
    }
    // Verify recovery independently of the Rust provisioner from the padded shares.
    let length = recovered.length;
    while (length && recovered[length - 1] === 32) length--;
    const seed = pbkdf2Sync(recovered.subarray(0, length), 'mnemonic', 2048, 64, 'sha512');
    recovered.fill(0);
    const key = await deriveEd25519Path(seed, [44, 607, 0]);
    seed.fill(0);
    const signer = keyPairFromSeed(key);
    key.fill(0);
    signer.secretKey.fill(0);
    assert.equal(signer.publicKey.toString('base64'), publicKey);
    const code = Cell.fromBase64('te6ccgEBAQEAGgAAMP8AIJgh10mDCLnyQN+Ahfgz0O0eIO1T2Q==');
    const data = beginCell().storeUint(0, 40).storeUint(0x7fff7ffd, 32).storeBuffer(signer.publicKey).endCell();
    assert.ok(contractAddress(0, { code, data }).equals(Address.parse(address)));
    await call('erase', { backup });
    await assert.rejects(call('export', { ...args, dc: 1 }));
  });

test('WalletTg rotation binds the new key proof to the existing account', () => {
  const old = keyPairFromSeed(randomBytes(32)), next = keyPairFromSeed(randomBytes(32));
  const address = new Address(0, randomBytes(32));
  const state = { publicKey: old.publicKey.toString('base64'), balance: '100000000', seqno: 2 };
  function rotation(key, hash) {
    const proof = beginCell().storeBuffer(Buffer.from('KEY_ROTATION')).storeInt(0, 8).storeBuffer(hash).endCell();
    const request = beginCell().storeUint(0xfbba99c8, 32).storeUint(0x7fff7ffd, 32)
      .storeUint(now() + 60, 32).storeUint(2, 32).storeBuffer(key.publicKey)
      .storeRef(beginCell().storeBuffer(sign(proof.hash(), key.secretKey)))
      .storeRef(beginCell().storeBuffer(randomBytes(32))).endCell();
    const body = beginCell().storeBuffer(sign(request.hash(), old.secretKey)).storeSlice(request.beginParse()).endCell();
    return { address: address.toRawString(),
      dataNormal: beginCell().store(storeMessage(external({ to: address, body }))).endCell().toBoc().toString('base64') };
  }
  assert.equal(validate(rotation(next, address.hash), state).amount, '0');
  assert.throws(() => validate(rotation(old, address.hash), state));
  assert.throws(() => validate(rotation(next, randomBytes(32)), state));
});

test('history uses the account-specific lt:hash, keeps delivery hashes and flags bounced transfers', async t => {
  const { history } = await import('./chain.mjs');
  const address = new Address(0, randomBytes(32)).toString({ testOnly: true, bounceable: false });
  const destination = new Address(0, randomBytes(32)).toRawString();
  const hash = randomBytes(32).toString('base64'), delivery = randomBytes(32).toString('base64');
  const tx = { lt: '123', hash, account: address, now: now(), total_fees: '12345', description: {},
    out_msgs: [{ value: '100000000', hash: delivery, destination }] };
  t.mock.method(globalThis, 'fetch', async () => Response.json({ transactions: [tx] }));
  const { items } = await history({ address, ids: ['123:' + hash] });
  assert.equal(items[0].deliveryHash, delivery);
  assert.equal(items[0].id, '123:' + hash);
  assert.equal(items[0].amount, '100000000');
  assert.equal(items[0].failed, false);
  tx.wallet_peer = { type: 'channel', channel_id: 42, address: 'channel-wallet' };
  tx.wallet_gasless = true;
  tx.wallet_suspected_spam = true;
  tx.wallet_nft = { address: 'nft-address', owner_address: 'owner-address', index: 7 };
  const [typed] = (await history({ address, ids: ['123:' + hash] })).items;
  assert.deepEqual(typed.peer, tx.wallet_peer);
  assert.equal(typed.gasless, true);
  assert.equal(typed.suspectedSpam, true);
  assert.deepEqual(typed.nft, tx.wallet_nft);
  assert.deepEqual((await history({ address, ids: ['124:' + hash] })).items, []);
  tx.in_msg = { source: destination, value: '100000000', bounced: true };
  tx.out_msgs = [];
  const page = await history({ address, offset: 0, limit: 1, inbound: true, outbound: false });
  assert.equal(page.items[0].failed, true);
  assert.equal(page.next, '1');
  const payload = randomBytes(160);
  const snake = beginCell().storeUint(0x2167da4b, 32).storeBuffer(payload.subarray(0, 100))
    .storeRef(beginCell().storeBuffer(payload.subarray(100))).endCell();
  tx.in_msg = { source: destination, value: '100000000', bounce: false,
    message_content: { body: snake.toBoc().toString('base64') } };
  tx.description = { aborted: true, compute_ph: { skipped: true } };
  tx.end_status = 'uninit';
  const [credit] = (await history({ address, offset: 0, limit: 1 })).items;
  assert.equal(credit.failed, false);
  assert.equal(credit.commentEncrypted, true);
  assert.equal(credit.comment, payload.toString('base64'));
  tx.out_msgs = [{ bounced: true }];
  assert.equal((await history({ address, offset: 0, limit: 1 })).items[0].failed, true);
});

test('history labels only wallet receipts confirmed by the matching finalized NFT transfer', async t => {
  const { history } = await import('./chain.mjs');
  const wallet = new Address(0, randomBytes(32));
  const address = friendly(wallet.toRawString());
  const nft = new Address(0, randomBytes(32));
  const source = nft.toRawString();
  const transactions = ['ok', 'wrong-owner', 'wrong-source', 'pending', 'aborted', 'unrelated'].map((hash, i) => ({
    hash, trace_id: 'trace-' + i, lt: String(i + 1), account: wallet.toRawString(), description: {},
    in_msg: { opcode: '0x05138d91', source, value: '1000000' }, out_msgs: []
  }));
  const actions = transactions.map(tx => ({
    type: 'nft_transfer', success: tx.hash !== 'aborted', trace_id: tx.trace_id,
    finality: tx.hash === 'pending' ? 'pending' : 'finalized',
    transactions: [tx.hash === 'unrelated' ? 'other' : tx.hash],
    details: { nft_item: tx.hash === 'wrong-source' ? address : source, nft_item_index: '550',
      new_owner: tx.hash === 'wrong-owner' ? source : wallet.toRawString() }
  }));
  const calls = [];
  t.mock.method(globalThis, 'fetch', async url => {
    calls.push(url.pathname);
    if (url.pathname === '/api/v3/transactions') return Response.json({ transactions });
    assert.deepEqual(url.searchParams.getAll('trace_id'), transactions.map(tx => tx.trace_id));
    return Response.json({ actions });
  });
  const { items, next } = await history({ address, offset: 0, limit: 6 });
  assert.deepEqual(calls, ['/api/v3/transactions', '/api/v3/actions']);
  assert.equal(next, '6');
  assert.equal(items.length, 6);
  assert.equal(items[0].id, '1:ok');
  assert.equal(items[0].nft.address, nft.toString({ testOnly: true }));
  assert.equal(items[0].nft.owner_address, address);
  assert.equal(items[0].nft.index, '550');
  assert(items.slice(1).every(item => !item.nft));
});

test('address lookup pairs unordered testnet account states with their current signing keys', async t => {
  const { accounts, friendly } = await import('./chain.mjs');
  const wallets = [0, 1].map(() => ({
    address: friendly(new Address(0, randomBytes(32)).toRawString()), anchor: randomBytes(32).toString('base64')
  }));
  const rotated = randomBytes(32);
  const response = [
    { address: Address.parse(wallets[1].address).toRawString(), balance: '0', status: 'uninit' },
    { address: Address.parse(wallets[0].address).toRawString(), balance: '42', status: 'active',
      code_boc: 'te6ccgEBAQEAGgAAMP8AIJgh10mDCLnyQN+Ahfgz0O0eIO1T2Q==',
      data_boc: beginCell().storeUint(0, 8).storeUint(2, 32).storeUint(0x7fff7ffd, 32)
        .storeBuffer(rotated).endCell().toBoc().toString('base64') }
  ];
  const fetch = t.mock.method(globalThis, 'fetch', async () => Response.json({ accounts: response }));
  const states = await accounts({ wallets });
  assert.equal(fetch.mock.callCount(), 1);
  assert.deepEqual(fetch.mock.calls[0].arguments[0].searchParams.getAll('address'), wallets.map(x => x.address));
  assert.equal(states[0].publicKey, rotated.toString('base64'));
  assert.equal(states[1].publicKey, wallets[1].anchor);
  response.pop();
  assert.deepEqual((await accounts({ wallets }))[0], { publicKey: wallets[0].anchor, balance: '0', seqno: 0 });
});
