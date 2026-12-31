import { settle } from './settlement.mjs';
import { Address, Cell } from '@ton/core';
import { mnemonicToPrivateKey } from '@ton/crypto';
import { readFileSync } from 'node:fs';
import { setTimeout as delay } from 'node:timers/promises';
import { collection, signBatch, walletFor } from './contracts.mjs';
import { account, rpc, verify, depositReceipt } from './ton.mjs';
import { Journal } from './journal.mjs';
import { publishMetadata } from './metadata.mjs';

const network = process.env.TESTGRAM_GIFT_ISSUER_NETWORK || 'testnet';
if (!['testnet', 'mainnet'].includes(network)) throw Error('Invalid network profile');
const prefix = network === 'mainnet' ? 'TESTGRAM_MAINNET_GIFT_ISSUER_' : 'TESTGRAM_GIFT_ISSUER_';
const env = key => process.env[prefix + key];
const config = {
  network,
  base: env('METADATA_BASE_URL'), images: env('IMAGE'), externalLink: env('EXTERNAL_LINK'),
  titles: JSON.parse(env('SERIES') || (network === 'testnet' ? '{"1":"Blue Star"}' : '{}'))
};
const domain = 'https://' + env('DOMAIN');
if (env('NETWORK') !== network || env('CONTRACT') !== 'wallet_highload_v3r1' ||
    ![domain + '/metadata', domain + '/gift'].includes(config.base) ||
    ![domain + '/images', domain + '/gift'].includes(config.images) ||
    !config.externalLink?.startsWith('https://') ||
    Address.parseFriendly(env('WALLET_ADDRESS')).isTestOnly !== (network === 'testnet')) throw Error('Invalid ' + network + ' profile');
const enabled = env('ENABLED') === 'true';
const issuerText = env('WALLET_ADDRESS');
const issuer = issuerText ? Address.parse(issuerText) : new Address(0, Buffer.alloc(32));
config.giftBase = domain + '/gift';
const historicalBase = domain + '/metadata';
const pin = env('COLLECTION_ADDRESS');
if (pin && network !== 'testnet') throw Error('Legacy collection pin is testnet-only');
if (pin && !collection(issuer, historicalBase, env('COLLECTION_GIFT_ID') || '1').address.equals(Address.parse(pin)))
  throw Error('Collection address mismatch');

async function sign(target, recipient, message) {
  const secret = JSON.parse(readFileSync('/run/secrets/issuer', 'utf8'));
  const key = await mnemonicToPrivateKey(secret.mnemonic.split(' '));
  const wallet = walletFor(key, 0);
  if (secret.network !== network || secret.contract !== env('CONTRACT') || !wallet.address.equals(issuer)
      || secret.code_hash !== wallet.init.code.hash().toString('hex')) throw Error('Signer mismatch');
  const state = await account(issuer, wallet.init.code, network);
  if (BigInt(state.balance) < message.info.value.coins + 50000000n) throw Error('Insufficient testnet balance');
  return journal.prepare(target, recipient, state.sync_utime, (sequence, createdAt) =>
    signBatch(key, sequence, createdAt, state.state === 'uninitialized', message));
}

const journal = new Journal('/state/' + network + '.sqlite');
const context = {
  config, issuer, verify, depositReceipt, journal, publishMetadata, broadcast, network,
  resolveSeries: async (giftId, slug) => {
    const options = { network, itemBase: config.giftBase, slug };
    if (network === 'testnet') {
      const legacy = collection(issuer, historicalBase, giftId, options);
      if (pin && giftId === (env('COLLECTION_GIFT_ID') || '1')) return legacy;
      if ((await account(legacy.address, legacy.init.code, network)).state === 'active') return legacy;
    }
    const v2 = { ...options, version: 'v2' };
    const previous = collection(issuer, historicalBase, giftId, v2);
    if ((await account(previous.address, previous.init.code, network)).state === 'active') return previous;
    return collection(issuer, config.giftBase + '/collection', giftId, v2);
  },
  enabled
};
export const execute = (...args) => settle(context, ...args);

async function broadcast({ key, recipient, message, result, confirmed }) {
  const boc = await sign(key, recipient, message);
  console.log(JSON.stringify({ ...result, messageHash: Cell.fromBase64(boc).hash().toString('hex') }));
  await rpc('sendBoc', { boc }, network);
  for (let attempt = 0; attempt < 20; attempt++) {
    await delay(2000);
    const done = await confirmed();
    if (done) return done;
  }
  throw Error('Pending: check status before retry');
}
