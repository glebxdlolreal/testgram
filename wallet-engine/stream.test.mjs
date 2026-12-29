import test from 'node:test';
import assert from 'node:assert/strict';
import { once, on } from 'node:events';
import { Address } from '@ton/core';
import WebSocket from 'ws';

test('anonymous stream verifies tickets and follows a first deposit through the finalized index',
  { timeout: 16000 }, async t => {
    delete process.env.TONCENTER_API_KEY;
    process.env.BRIDGE_DB = ':memory:';
    process.env.PORT = '0';
    const { startBridge, stream } = await import('./bridge.mjs');
    const server = startBridge();
    t.after(() => server.close());
    await once(server, 'listening');
    const url = 'ws://127.0.0.1:' + server.address().port + new URL(stream().url).pathname;
    const socket = new WebSocket(url);
    t.after(() => socket.terminate());
    await once(socket, 'open');
    const replay = new WebSocket(url);
    t.after(() => replay.terminate());
    await assert.rejects(once(replay, 'open'));

    const address = new Address(0, Buffer.alloc(32, 1));
    const account = address.toRawString();
    const lt = '9007199254740993';
    const state = { address: account, last_transaction_lt: lt, balance: '100000000' };
    let polls = 0;
    t.mock.method(globalThis, 'fetch', async url => {
      if (url.pathname === '/api/v3/accountStates')
        return Response.json({ accounts: polls++ ? [state] : [] });
      assert.equal(url.pathname, '/api/v3/transactions');
      assert.equal(url.searchParams.get('start_lt'), '1');
      assert.equal(url.searchParams.get('end_lt'), lt);
      return Response.json({ transactions: [{ account, lt: '0' }, { account, lt }] });
    });
    const events = on(socket, 'message');
    const read = async () => JSON.parse((await events.next()).value[0]);
    const send = request => socket.send(JSON.stringify(request));
    send({ id: 1, operation: 'subscribe', addresses: [address.toString({ testOnly: true })],
      types: ['transactions', 'account_state_change'] });
    assert.deepEqual(await read(), { status: 'subscribed', id: 1 });
    send({ id: 2, operation: 'ping' });
    assert.deepEqual(await read(), { status: 'pong', id: 2 });
    assert.deepEqual(await read(), { type: 'transactions', finality: 'finalized', transactions: [{ account, lt }] });
    assert.deepEqual(await read(), { type: 'account_state_change', finality: 'finalized', account, state });
    send({ id: 3, operation: 'unsubscribe' });
    assert.deepEqual(await read(), { status: 'unsubscribed', id: 3 });
    await events.return();
  });
