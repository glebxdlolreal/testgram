import test from 'node:test';
import assert from 'node:assert/strict';
import { Blockchain } from '@ton/sandbox';
import { keyPairFromSeed } from '@ton/crypto';
import { randomBytes } from 'node:crypto';
import { Address, beginCell } from '@ton/core';
import { collection, signBatch, testAddress, transferBody, walletFor } from './contracts.mjs';

const base = 'https://testgramnft.xie.su/metadata';

test('testnet collection addresses are stable and scoped to a series', () => {
  const mint = Address.parse('0QC5lr8s7yvXqZXZnt1ntd2sGjugO58Nxj0IPnCaIpe3jAX5');
  const series = id => collection(mint, base, id);
  assert.equal(testAddress(series('1').address), 'kQAK2FRi2tEYz64kDJCS38niDFZtYBzxAybjeNzcZ1ZIalHi');
  assert.notEqual(testAddress(series('5936013938331222567').item('1').address),
    testAddress(series('5936013938331222568').item('1').address));
  assert.throws(() => series(5936013938331222567));
  assert.throws(() => series('01'));
});

test('v2 collection has separate testnet and mainnet addresses and rejects invalid indices', async () => {
  const mint = Address.parse('0QC5lr8s7yvXqZXZnt1ntd2sGjugO58Nxj0IPnCaIpe3jAX5');
  const test = collection(mint, base, '40', { version: 'v2', network: 'testnet' });
  const main = collection(mint, base, '40', { version: 'v2', network: 'mainnet' });
  assert.notEqual(testAddress(test.address), testAddress(collection(mint, base, '40').address));
  assert.notEqual(testAddress(test.address, 'testnet'), testAddress(main.address, 'mainnet'));
  assert.match(test.uri, /testnet-v2-40\.json$/);
  assert.match(main.uri, /mainnet-v2-40\.json$/);
  const chain = await Blockchain.create();
  const alice = await chain.treasury('v2-owner');
  const series = collection(alice.address, base, '40', { version: 'v2', network: 'testnet' });
  await alice.send({ to: series.address, value: 100000000n, init: series.init, bounce: false });
  await assert.rejects(chain.runGetMethod(series.address, 'get_nft_address_by_index', [{ type: 'int', value: 0n }]), /410/);
});

function checkUri(cell, uri) {
  const s = cell.beginParse();
  assert.equal(s.loadUint(8), 1);
  assert.equal(s.loadStringTail(), uri);
}

test('Highload first deployment, sparse mint, transfer and replay protection', async () => {
  const chain = await Blockchain.create();
  const alice = await chain.treasury('alice');
  const bob = await chain.treasury('bob');
  const key = keyPairFromSeed(randomBytes(32));
  const wallet = walletFor(key, 0);
  const series = collection(wallet.address, base, '1');
  const item = series.item('40');
  const now = Math.floor(Date.now() / 1000);
  chain.now = now;
  const send = async (id, msg) => chain.sendMessage(await signBatch(key, id, now - 60, id === 0, msg));
  await alice.send({ to: wallet.address, value: 1000000000n, bounce: false });
  await send(0, series.deploy());
  const get = async (address, method, args) => (await chain.runGetMethod(address, method, args)).stackReader;
  const data = await get(series.address, 'get_collection_data');
  assert.equal(data.readNumber(), -1);
  checkUri(data.readCell(), series.uri);
  assert(data.readAddress().equals(wallet.address));
  const num = { type: 'int', value: 40n };
  assert((await get(series.address, 'get_nft_address_by_index', [num])).readAddress().equals(item.address));
  const mint = item.mint(alice.address, 1);
  const denied = await bob.send({ to: series.address, value: 90000000n, body: mint.body });
  assert(denied.transactions.some(tx => tx.description.computePhase?.exitCode === 401));
  assert.equal((await chain.getContract(item.address)).accountState?.type, 'uninit');
  await send(1, mint);
  async function owner() {
    const nft = await get(item.address, 'get_nft_data');
    assert.equal(nft.readNumber(), -1);
    assert.equal(nft.readNumber(), 40);
    assert(nft.readAddress().equals(series.address));
    const owner = nft.readAddress();
    const full = await get(series.address, 'get_nft_content', [num, { type: 'cell', cell: nft.readCell() }]);
    checkUri(full.readCell(), item.uri);
    return owner;
  }
  assert((await owner()).equals(alice.address));
  const transfer = { to: item.address, value: 50000000n,
    body: transferBody(2, alice.address, bob.address, 1000000n, beginCell().storeUint(42, 32).endCell()) };
  await bob.send(transfer);
  assert((await owner()).equals(alice.address));
  await alice.send(transfer);
  assert((await owner()).equals(bob.address));
  await send(1023, mint);
  assert((await owner()).equals(bob.address));
});
