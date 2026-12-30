import { settle } from './settlement.mjs';
import { Address, Cell } from '@ton/core';
import { mnemonicToPrivateKey } from '@ton/crypto';
import { readFileSync } from 'node:fs';
import { setTimeout as delay } from 'node:timers/promises';
import { collection, signBatch, walletFor } from './contracts.mjs';
import { account, rpc, verify, depositReceipt } from './ton.mjs';
import { Journal } from './journal.mjs';
import { publishMetadata } from './metadata.mjs';

const env = key => process.env['TESTGRAM_GIFT_ISSUER_' + key];
const config = {
  base: env('METADATA_BASE_URL'), images: env('IMAGE'), externalLink: env('EXTERNAL_LINK'),
  titles: JSON.parse(env('SERIES') || '{"1":"Blue Star"}')
};
const domain = 'https://' + env('DOMAIN');
if (env('NETWORK') !== 'testnet' || env('CONTRACT') !== 'wallet_highload_v3r1' ||
    config.base !== domain + '/metadata' || config.images !== domain + '/images' ||
    config.externalLink !== 'https://testgramfragment.xie.su' ||
    !Address.parseFriendly(env('WALLET_ADDRESS')).isTestOnly) throw Error('Invalid testnet profile');
const issuer = Address.parse(env('WALLET_ADDRESS'));
const pin = env('COLLECTION_ADDRESS');
if (pin && !collection(issuer, config.base, env('COLLECTION_GIFT_ID') || '1').address.equals(Address.parse(pin)))
  throw Error('Collection address mismatch');

async function sign(target, recipient, message) {
  const secret = JSON.parse(readFileSync('/run/secrets/issuer', 'utf8'));
  const key = await mnemonicToPrivateKey(secret.mnemonic.split(' '));
  const wallet = walletFor(key, 0);
  if (secret.network !== 'testnet' || secret.contract !== env('CONTRACT') || !wallet.address.equals(issuer)
      || secret.code_hash !== wallet.init.code.hash().toString('hex')) throw Error('Signer mismatch');
  const state = await account(issuer, wallet.init.code);
  if (BigInt(state.balance) < message.info.value.coins + 50000000n) throw Error('Insufficient testnet balance');
  return journal.prepare(target, recipient, state.sync_utime, (sequence, createdAt) =>
    signBatch(key, sequence, createdAt, state.state === 'uninitialized', message));
}

const journal = new Journal('/state/testnet.sqlite');
const context = {
  config, issuer, verify, depositReceipt, journal, publishMetadata, broadcast,
  enabled: env('ENABLED') === 'true'
};
export const execute = (...args) => settle(context, ...args);

async function broadcast({ key, recipient, message, result, confirmed }) {
  const boc = await sign(key, recipient, message);
  console.log(JSON.stringify({ ...result, messageHash: Cell.fromBase64(boc).hash().toString('hex') }));
  await rpc('sendBoc', { boc });
  for (let attempt = 0; attempt < 12; attempt++) {
    await delay(3500);
    const done = await confirmed();
    if (done) return done;
  }
  throw Error('Pending: check status before retry');
}
