import test from 'node:test';
import assert from 'node:assert/strict';
import { Blockchain } from '@ton/sandbox';
import { Address, Cell } from '@ton/core';
import { keyPairFromSeed } from '@ton/crypto';
import { randomBytes } from 'node:crypto';
import { signBatch, testAddress, walletFor } from './contracts.mjs';
import { Journal } from './journal.mjs';
import { settle } from './settlement.mjs';

test('first withdrawal of a new series, retry, deposit BOC, release and next item', async t => {
  const chain = await Blockchain.create();
  const alice = await chain.treasury('alice');
  const bob = await chain.treasury('bob');
  const key = keyPairFromSeed(randomBytes(32));
  const issuer = walletFor(key, 0).address;
  await alice.send({ to: issuer, value: 1000000000n, bounce: false });
  const journal = new Journal(':memory:');
  t.after(() => journal.db.close());
  const published = [];
  const notifications = [];
  let sends = 0;
  const ctx = {
    enabled: true, issuer, journal, config: { base: 'https://testgramnft.xie.su/metadata', giftBase: 'https://testgramnft.xie.su/gift' },
    publishMetadata: async (_, series, id, num, title) => published.push([id, num, title]),
    verify: async (series, item) => {
      const address = (item || series).address;
      if ((await chain.getContract(address)).accountState?.type !== 'active') return null;
      if (!item) return { tx: 'collection' };
      const data = (await chain.runGetMethod(address, 'get_nft_data')).stackReader;
      assert.equal(data.readNumber(), -1);
      data.readBigNumber();
      assert(data.readAddress().equals(series.address));
      const owner = testAddress(data.readAddress());
      const uri = data.readCell().beginParse();
      assert.equal(uri.loadUint(8), 1);
      assert.equal(uri.loadStringTail(), 'https://testgramnft.xie.su/gift/' + item.name + '.json');
      return { owner, tx: String(sends) };
    },
    broadcast: async ({ key: target, recipient, message, confirmed }) => {
      const boc = await journal.prepare(target, recipient, Math.floor(Date.now()/1000),
        (seq, created) => signBatch(key, seq, created, seq === 0, message));
      const { transactions } = await chain.sendMessage(Cell.fromBase64(boc));
      sends++;
      for (const { inMessage: msg } of transactions) {
        if (msg?.info.type !== 'internal' || msg.body.bits.length < 32) continue;
        const body = msg.body.beginParse();
        if (body.loadUint(32) !== 0x05138d91) continue;
        notifications.push({ from: testAddress(msg.info.src), to: testAddress(msg.info.dest),
          operation: body.loadUintBig(64), previous: testAddress(body.loadAddress()), value: msg.info.value.coins });
      }
      if (sends === 2) throw Error('Interrupted after mint');
      return confirmed();
    }
  };

  const id = '5936013938331222567';
  const run = (action, operation, to = alice, num = '42') =>
    settle(ctx, action, id, num, testAddress(to.address), operation, 'Plush Pepe', undefined, undefined, 'Plush-Pepe-' + num);
  await assert.rejects(run('mint', '1'), /invalid/);
  await assert.rejects(run('withdraw', '1'), /Interrupted/);
  assert.equal((await run('status', '1')).chain.owner, testAddress(issuer));
  assert.equal(notifications.length, 0);
  await assert.rejects(run('withdraw', '1', bob), /Recipient conflict/);
  const wallet = alice.address.toString({ testOnly: true, bounceable: false });
  const first = await settle(ctx, 'withdraw', id, '42', wallet, '1', 'Plush Pepe', undefined, undefined, 'Plush-Pepe-42');
  assert.equal(first.chain.owner, wallet);
  assert.equal((await run('withdraw', '1')).item, first.item);
  assert.equal(sends, 3);
  assert.deepEqual(notifications, [{ from: first.item, to: testAddress(alice.address),
    operation: 1n, previous: testAddress(issuer), value: 1000000n }]);
  assert.deepEqual(published, [[id, null, 'Plush Pepe'], [id, '42', 'Plush Pepe']]);
  await assert.rejects(run('deposit', '2', bob), /Not owner/);
  const deposit = await run('deposit', '2');
  assert.equal((await run('receipt', '2')).tx, null);
  await alice.send({ to: Address.parse(deposit.item), value: BigInt(deposit.amount),
    body: Cell.fromBase64(deposit.payload) });
  assert.equal((await run('status', '2')).chain.owner, testAddress(issuer));
  const release = await run('withdraw', '3', bob);
  assert.equal(release.item, first.item);
  assert.equal(release.chain.owner, testAddress(bob.address));
  assert.equal(notifications[1].to, testAddress(bob.address));
  const next = await run('withdraw', '4', alice, '900');
  assert.equal(next.collection, first.collection);
  assert.notEqual(next.item, first.item);
  assert.equal(sends, 6);
  assert.equal(notifications[2].from, next.item);
});
