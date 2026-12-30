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
  let sends = 0;
  const ctx = {
    enabled: true, issuer, journal, config: { base: 'https://testgramnft.xie.su/metadata' },
    publishMetadata: async (_, series, id, num, title) => published.push([id, num, title]),
    verify: async (series, item) => {
      const address = (item || series).address;
      if ((await chain.getContract(address)).accountState?.type !== 'active') return null;
      if (!item) return { tx: 'collection' };
      const data = (await chain.runGetMethod(address, 'get_nft_data')).stackReader;
      assert.equal(data.readNumber(), -1);
      data.readBigNumber();
      assert(data.readAddress().equals(series.address));
      return { owner: testAddress(data.readAddress()), tx: String(sends) };
    },
    broadcast: async ({ message, confirmed }) => {
      await chain.sendMessage(await signBatch(key, sends, Math.floor(Date.now()/1000) - 60, sends === 0, message));
      sends++;
      return confirmed();
    }
  };

  const id = '5936013938331222567';
  const run = (action, operation, to = alice, num = '42') =>
    settle(ctx, action, id, num, testAddress(to.address), operation, 'Plush Pepe');
  const first = await run('withdraw', '1');
  assert.equal(first.chain.owner, testAddress(alice.address));
  assert.equal((await run('withdraw', '1')).item, first.item);
  assert.equal(sends, 2);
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
  const next = await run('withdraw', '4', alice, '900');
  assert.equal(next.collection, first.collection);
  assert.notEqual(next.item, first.item);
  assert.equal(sends, 4);
});
