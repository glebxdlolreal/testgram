import { Address, Cell } from '@ton/core';
import { setTimeout as delay } from 'node:timers/promises';
import { testAddress } from './contracts.mjs';

let next = 0;
export async function rpc(method, params, network = 'testnet') {
  for (let attempt = 0; attempt < 4; attempt++) {
    await delay(Math.max(0, next - Date.now()));
    next = Date.now() + 1200;
    const headers = { 'Content-Type': 'application/json' };
    if (process.env.TONCENTER_API_KEY) headers['X-API-Key'] = process.env.TONCENTER_API_KEY;
    const endpoint = network === 'mainnet' ? 'https://toncenter.com/api/v2/jsonRPC' : 'https://testnet.toncenter.com/api/v2/jsonRPC';
    const res = await fetch(endpoint, {
      method: 'POST', headers, redirect: 'error', signal: AbortSignal.timeout(15000),
      body: JSON.stringify({ jsonrpc: '2.0', id: 'issuer', method, params })
    });
    if (res.status === 429) {
      await delay(2000 * (attempt + 1));
      continue;
    }
    if (!res.ok) throw Error(method + ' HTTP ' + res.status);
    const json = await res.json();
    if (!json.ok) throw Error(method + ' rejected by TON Center');
    return json.result;
  }
  throw Error('TON Center rate limit');
}

export async function account(address, code, network = 'testnet') {
  const state = await rpc('getAddressInformation', { address: address.toString({ testOnly: network === 'testnet' }) }, network);
  if (!Number.isSafeInteger(state.sync_utime) || Math.abs(state.sync_utime - Date.now() / 1000) > 90)
    throw Error('Stale chain state');
  if (state.state === 'uninitialized') return state;
  if (state.state !== 'active' || !Cell.fromBase64(state.code).equals(code))
    throw Error('Unexpected contract or frozen account');
  return state;
}

export async function verify(series, item, num, network = 'testnet') {
  if (!item) {
    const state = await account(series.address, series.init.code, network);
    if (state.state !== 'active') return null;
    if (!Cell.fromBase64(state.data).equals(series.init.data)) throw Error('Collection data mismatch');
    return { tx: await finalized(series.address, state, network) };
  }

  // The item data contains and authenticates its collection address. Once the
  // collection has been deployed, polling it again for every item confirmation
  // doubles anonymous TON Center traffic and makes withdrawals hit rate limits.
  const nft = await account(item.address, item.code, network);
  if (nft.state !== 'active') return null;
  const data = Cell.fromBase64(nft.data).beginParse();
  if (data.loadUintBig(64) !== BigInt(num) || !data.loadAddress().equals(series.address))
    throw Error('Item identity mismatch');
  const owner = data.loadAddress();
  const content = data.loadRef().beginParse();
  if (content.loadUint(8) !== 1) throw Error('Item URI mismatch');
  const uri = content.loadStringTail();
  if (uri !== item.uri && uri !== item.legacyUri) throw Error('Item URI mismatch');
  return { tx: await finalized(item.address, nft, network), owner: testAddress(owner, network), uri };
}

export function matchesDeposit(tx, item, sender, body) {
  const msg = tx.in_msg;
  return tx.finality === 'finalized' && !tx.emulated && tx.description.aborted === false &&
    tx.description.compute_ph?.success === true && !!msg?.source && !msg.bounced &&
    Address.parse(tx.account).equals(item) && Address.parse(msg.destination).equals(item) &&
    Address.parse(msg.source).equals(sender) && msg.message_content?.hash === body.hash().toString('base64');
}

async function finalized(address, state, network) {
  const hash = state.last_transaction_id.hash;
  const [tx] = await history(address, network, 1, hash);
  // Non-final does not mean uninitialized: never submit another mint in this state.
  if (!tx || tx.hash !== hash || tx.finality !== 'finalized' || tx.emulated ||
      !Address.parse(tx.account).equals(address)) throw Error('Pending finality');
  return hash;
}

async function history(item, network, limit, hash) {
  const url = new URL(network === 'mainnet' ? 'https://toncenter.com/api/v3/transactions' : 'https://testnet.toncenter.com/api/v3/transactions');
  url.searchParams.set('account', item.toString({ testOnly: network === 'testnet' }));
  url.searchParams.set('limit', String(limit));
  if (hash) url.searchParams.set('hash', hash);
  const headers = process.env.TONCENTER_API_KEY ? { 'X-API-Key': process.env.TONCENTER_API_KEY } : {};
  // Retry only the index read, without restarting settlement or rebroadcasting.
  for (let attempt = 1; ; attempt++) {
    await delay(Math.max(0, next - Date.now()));
    next = Date.now() + 1200;
    const res = await fetch(url, { headers, redirect: 'error', signal: AbortSignal.timeout(15000) });
    if (res.ok) return (await res.json()).transactions;
    await res.body?.cancel();
    const retryAfter = Number(res.headers.get('retry-after'));
    if (attempt >= 3 || ![429, 502, 503, 504].includes(res.status) || retryAfter > 10)
      throw Error('TON history unavailable: HTTP ' + res.status);
    await delay(Math.max(2 * attempt, retryAfter || 0) * 1000);
  }
}

export async function depositReceipt(item, sender, body, network = 'testnet') {
  const transactions = await history(item, network, 100);
  return transactions.find(tx => matchesDeposit(tx, item, sender, body))?.hash;
}
