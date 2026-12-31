import { setTimeout as delay } from 'node:timers/promises';
import { Address, beginCell, Cell, contractAddress, loadMessage, loadMessageRelaxed } from '@ton/core';
import { signVerify } from '@ton/crypto';
import { createHash } from 'node:crypto';
import { fail } from './socket.mjs';

export const domain = process.env.WALLET_DOMAIN || 'testgramton.xie.su';
export const now = () => Math.floor(Date.now() / 1000);
export const network = process.env.WALLET_NETWORK || 'testnet';
if (!['testnet', 'mainnet'].includes(network)) throw Error('WALLET_NETWORK_INVALID');
export const testnet = network === 'testnet';
export const toncenterHost = testnet ? 'testnet.toncenter.com' : 'toncenter.com';
const walletId = testnet ? 0x7fff7ffd : 0x7fff7f11;
const from64 = s => Buffer.from(s, 'base64');
const sha = (...data) => createHash('sha256').update(Buffer.concat(data)).digest();
function parseAddress(address) {
  if (!testnet && Address.isFriendly(address) && Address.parseFriendly(address).isTestOnly)
    fail('WALLET_NETWORK_INVALID');
  return Address.parse(address);
}
export const friendly = address => parseAddress(address).toString({ testOnly: testnet, bounceable: false });

const endpoints = new Set([
  '/api/v2/runGetMethod', '/api/v2/getAddressInformation', '/api/v2/getWalletInformation',
  '/api/v2/getTransactions', '/api/v2/getConfigParam', '/api/v2/getMasterchainInfo',
  '/api/v2/estimateFee', '/api/v3/walletInformation', '/api/v3/addressInformation',
  '/api/v3/accountStates', '/api/v3/transactions', '/api/v3/transactionsByMessage',
  '/api/v3/messages', '/api/v3/traces', '/api/v3/jetton/wallets', '/api/v3/jetton/masters',
  '/api/v3/nft/items', '/api/v3/nft/collections', '/api/v3/dns/records', '/api/v3/actions',
  '/api/v3/estimateFee', '/api/v3/runGetMethod', '/api/v3/decode', '/api/emulate/v1/emulateTrace'
]);

// Android uses JSON-RPC before emulateTrace. Rebuild only the two wallet reads:
// the same endpoint also accepts sendBoc, which must go through wallet.sendTransfer.
function walletRead(payload) {
  let request;
  try { request = JSON.parse(payload); } catch { fail('TONCENTER_REQUEST_INVALID'); }
  const { jsonrpc, id, method, params } = request ?? {};
  if (jsonrpc !== '2.0' || typeof id !== 'string' || method !== 'runGetMethod' ||
      !['seqno', 'get_public_key'].includes(params?.method) ||
      !Array.isArray(params.stack) || params.stack.length !== 0 ||
      typeof params.address !== 'string')
    fail('TONCENTER_REQUEST_INVALID');
  let address;
  try { address = parseAddress(params.address).toRawString(); } catch { fail('TONCENTER_REQUEST_INVALID'); }
  return { jsonrpc, id, method, params: { address, method: params.method, stack: [] } };
}

export async function proxy({ endpoint, query, post, payload }, anonymous = false) {
  if (endpoint === '/api/v2/jsonRPC') {
    if (anonymous || !post || query) fail('TONCENTER_REQUEST_INVALID');
    return center(endpoint, {}, walletRead(payload));
  }
  if (!endpoints.has(endpoint) || query?.length > 8192 || (!post && payload)) fail('TONCENTER_REQUEST_INVALID');
  const params = new URLSearchParams(query || '');
  for (const k of params.keys()) if (/api[-_]?key/i.test(k)) fail();
  return center(endpoint, params, post ? JSON.parse(payload || '{}') : undefined, anonymous);
}

// Anonymous TON Center access is limited to one request per second, including broadcasts.
let nextRequest = 0;
async function center(endpoint, query, body, anonymous = false) {
  if (anonymous || !process.env.TONCENTER_API_KEY) {
    const wait = Math.max(0, nextRequest - Date.now());
    if (wait > 5000) fail('FLOOD_WAIT_5', 420);
    nextRequest = Date.now() + wait + 1100;
    if (wait) await delay(wait);
  }
  const url = new URL(endpoint, 'https://' + toncenterHost);
  url.search = new URLSearchParams(query).toString();
  const headers = { 'content-type': 'application/json' };
  if (!anonymous && process.env.TONCENTER_API_KEY) headers['X-API-Key'] = process.env.TONCENTER_API_KEY;
  const response = await fetch(url, { method: body ? 'POST' : 'GET', redirect: 'error',
    body: JSON.stringify(body), signal: AbortSignal.timeout(8000), headers })
    .catch(() => fail('TONCENTER_UNAVAILABLE', 500));
  if (!response.ok) fail(response.status === 429 ? 'FLOOD_WAIT_5' : 'TONCENTER_UNAVAILABLE', response.status === 429 ? 420 : 500);
  const chunks = [];
  let size = 0;
  for await (const chunk of response.body) {
    if ((size += chunk.length) > 4194304) fail('TONCENTER_RESPONSE_TOO_LARGE');
    chunks.push(chunk);
  }
  return JSON.parse(Buffer.concat(chunks));
}

let checkedUntil = 0;
export async function checkConfig() {
  if (now() >= checkedUntil) {
    const data = await center('/api/v2/getConfigParam', { config_id: -123 });
    if (!data.ok || !data.result?.config?.bytes || !Cell.fromBase64(data.result.config.bytes).refs.length)
      fail('WALLET_CONFIG_MISSING', 503);
    checkedUntil = now() + 3600;
  }
  return true;
}

export async function account({ address, anchor }) {
  const info = await center('/api/v3/addressInformation', { address });
  return readAccount(info, anchor);
}

// The on-chain signing key can change before the owner refreshes the backup.
// Resolve by address, not by response order; TON Center can reorder the batch.
export async function accounts({ wallets }) {
  if (wallets.length > 100) fail();
  const states = [];
  for (let start = 0; start < wallets.length; start += 50) {
    const batch = wallets.slice(start, start + 50);
    const query = new URLSearchParams({ include_boc: 'true', limit: '50' });
    for (const { address } of batch) query.append('address', address);
    const data = await center('/api/v3/accountStates', query);
    const index = new Map(data.accounts.map(x => [friendly(x.address), x]));
    for (const { address, anchor } of batch) {
      const info = index.get(address);
      // The v3 index omits never-funded addresses. Only address discovery uses
      // this batch. Spending and force checks always read addressInformation.
      states.push(info ? readAccount({ ...info, code: info.code_boc, data: info.data_boc }, anchor)
        : readAccount({ status: 'nonexist', balance: '0' }, anchor));
    }
  }
  return states;
}

function readAccount(info, anchor) {
  const balance = BigInt(info.balance).toString();
  if (info.status === 'uninit' || info.status === 'nonexist') return { balance, seqno: 0, publicKey: anchor };
  if (info.status !== 'active') fail('WALLET_FROZEN');
  // Only the WalletTg trampoline delegates execution to config parameter -123.
  if (!info.code || Cell.fromBase64(info.code).hash().toString('hex') !==
      '9149ae51c1e4689710cebf7830297b16acfbadb363a920a537893e7ffeeca768') fail('WALLET_CODE_INVALID');
  const data = Cell.fromBase64(info.data).beginParse();
  if (data.loadUint(8) !== 0) fail('WALLET_REVISION_INVALID');
  const seqno = data.loadUint(32);
  if (data.loadUint(32) !== walletId) fail('WALLET_NETWORK_INVALID');
  return { balance, seqno, publicKey: data.loadBuffer(32).toString('base64') };
}

export function verifyProof({ address, publicKey, payload, timestamp, signature }, host = domain) {
  const addr = parseAddress(address);
  const wc = Buffer.alloc(4), size = Buffer.alloc(4), ts = Buffer.alloc(8);
  wc.writeInt32BE(addr.workChain);
  size.writeUInt32LE(Buffer.byteLength(host));
  ts.writeBigUInt64LE(BigInt(timestamp));
  const item = sha(Buffer.from('ton-proof-item-v2/'), wc, addr.hash, size, Buffer.from(host), ts, Buffer.from(payload));
  const digest = sha(Buffer.from([255, 255]), Buffer.from('ton-connect'), item);
  if (timestamp < now() - 180 || timestamp > now() + 30 || !signVerify(digest, from64(signature), from64(publicKey)))
    fail('WALLET_PROOF_INVALID');
}

export async function proof(args, host) {
  verifyProof(args, host);
  if ((await account(args)).publicKey !== args.publicKey) fail('WALLET_PROOF_INVALID');
  return true;
}

export function validate(args, state) {
  const root = Cell.fromBase64(args.dataNormal);
  const message = loadMessage(root.beginParse());
  const address = parseAddress(args.address);
  if (message.info.type !== 'external-in' || !message.info.dest.equals(address) ||
      (message.init && !contractAddress(0, message.init).equals(address))) fail('WALLET_NETWORK_INVALID');
  const body = message.body.beginParse();
  const signature = body.loadBuffer(64);
  const digest = body.asCell().hash();
  const op = body.loadUint(32);
  if (body.loadUint(32) !== walletId) fail(testnet ? 'WALLET_TESTNET_SIGNATURE_REQUIRED' : 'WALLET_NETWORK_INVALID');
  if (!signVerify(digest, signature, from64(state.publicKey))) fail('WALLET_SIGNATURE_INVALID');
  const until = body.loadUint(32);
  if (until <= now() || body.loadUint(32) !== state.seqno) fail('WALLET_SEQNO_INVALID');
  const transfers = [];
  function outgoing(slice) {
    const mode = slice.loadUint(8);
    const { info } = loadMessageRelaxed(slice.loadRef().beginParse());
    if (info.type !== 'internal' || !(mode & 2) || (mode & ~3)) fail();
    transfers.push(info);
  }
  if (op === 0x63896e75) outgoing(body);
  else if (op === 0x73896e75) {
    const count = body.loadUint(8);
    let chunk = body.loadMaybeRef();
    while (chunk) {
      const part = chunk.beginParse();
      chunk = part.loadMaybeRef();
      while (part.remainingRefs) outgoing(part);
      part.endParse();
    }
    if (!count || transfers.length !== count) fail();
  } else if (op === 0xfbba99c8) {
    const next = body.loadBuffer(32);
    const rotation = body.loadRef().beginParse();
    const signature = rotation.loadBuffer(64);
    rotation.endParse();
    const old = body.loadRef().beginParse();
    old.loadBuffer(32);
    old.endParse();
    const payload = beginCell().storeBuffer(Buffer.from('KEY_ROTATION')).storeInt(address.workChain, 8)
      .storeBuffer(address.hash).endCell();
    if (next.equals(from64(state.publicKey)) || !signVerify(payload.hash(), signature, next)) fail('WALLET_PROOF_INVALID');
  } else fail();
  body.endParse();
  const amount = transfers.reduce((sum, m) => sum + m.value.coins, 0n);
  if (args.recipient && (transfers.length !== 1 || !transfers[0].dest.equals(parseAddress(args.recipient)) ||
      amount < BigInt(args.minimum))) fail('WALLET_TRANSFER_INVALID');
  if (BigInt(state.balance) <= amount) fail('WALLET_BALANCE_TOO_LOW');
  return { msgHash: root.hash().toString('base64'), amount: String(amount) };
}

export async function broadcast(args) {
  await checkConfig();
  const receipt = validate(args, await account(args));
  const response = await center('/api/v2/sendBocReturnHash', {}, { boc: args.dataNormal });
  if (!response.ok || !response.result?.hash) fail('WALLET_BROADCAST_FAILED');
  return { ...receipt, msgHash: response.result.hash };
}

export async function nfts({ address, offset, limit }) {
  const data = await center('/api/v3/nft/items', { owner_address: address, offset, limit, sort: 'asc' });
  return data.nft_items.filter(x => x.owner_address && friendly(x.owner_address) === address)
    .map(x => ({ ...x, address: parseAddress(x.address).toString({ testOnly: testnet }),
      owner_address: address, collection_address: x.collection_address
        ? parseAddress(x.collection_address).toString({ testOnly: testnet }) : null }));
}

// Telegram carries the encrypted payload as base64 without the TON opcode or cell framing.
function comment(content) {
  if (content?.decoded?.type === 'text_comment') return { comment: content.decoded.comment };
  if (!content?.body || content.body.length > 8192) return {};
  try {
    let slice = Cell.fromBase64(content.body).beginParse();
    const opcode = slice.loadUint(32);
    if (opcode !== 0x2167da4b && opcode !== 0) return {};
    const chunks = [];
    let size = 0;
    for (;;) {
      if (slice.remainingBits % 8 || slice.remainingRefs > 1) return {};
      const bytes = slice.loadBuffer(slice.remainingBits / 8);
      if ((size += bytes.length) > 1024) return {};
      chunks.push(bytes);
      if (!slice.remainingRefs) break;
      slice = slice.loadRef().beginParse();
    }
    const data = Buffer.concat(chunks);
    if (!opcode && size) return { comment: new TextDecoder('utf-8', { fatal: true }).decode(data) };
    if (opcode && size >= 64 && !(size % 16))
      return { comment: data.toString('base64'), commentEncrypted: true };
  } catch { /* An unrecognized message body must not hide a transfer. */ }
  return {};
}

function transaction(tx) {
  const incoming = Boolean(tx.in_msg?.source);
  const msg = incoming ? tx.in_msg : tx.out_msgs[0];
  const peer = incoming ? msg.source : msg?.destination;
  const typedPeer = tx.wallet_peer && typeof tx.wallet_peer === 'object' && !Array.isArray(tx.wallet_peer)
    ? tx.wallet_peer
    : peer ? { type: 'address', address: friendly(peer) } : { type: 'unsupported' };
  // The first non-bounceable credit to an undeployed wallet skips execution.
  // TON records an aborted compute phase even though the funds were credited.
  const firstCredit = incoming && msg.bounce === false && tx.end_status === 'uninit' &&
    tx.description.compute_ph?.skipped && tx.out_msgs.length === 0 && BigInt(msg.value) > 0n;
  return {
    id: tx.lt + ":" + tx.hash, hash: tx.hash, date: tx.now, fee: tx.total_fees, incoming,
    failed: Boolean(msg?.bounced || tx.out_msgs.some(m => m.bounced) || tx.description.action?.success === false ||
      tx.description.action?.no_funds || (!firstCredit && (tx.description.aborted || tx.description.compute_ph?.success === false))),
    keyChange: tx.out_msgs.some(m => m.opcode === '0xeba19948'),
    peer: typedPeer, gasless: tx.wallet_gasless === true,
    suspectedSpam: tx.wallet_suspected_spam === true,
    nft: tx.wallet_nft && typeof tx.wallet_nft === 'object' && !Array.isArray(tx.wallet_nft)
      ? tx.wallet_nft : undefined,
    deliveryHash: incoming ? undefined : msg?.hash,
    amount: incoming ? msg.value : String(tx.out_msgs.reduce((n, m) => n + BigInt(m.value || 0), 0n)),
    ...comment(msg?.message_content)
  };
}

// A TEP-62 ownership_assigned opcode alone is not proof of a transfer. Match
// the wallet transaction to a finalized NFT action in the same trace.
async function attachReceipts(address, receipts) {
  if (!receipts.size) return;
  const query = new URLSearchParams({ action_type: 'nft_transfer', limit: '100' });
  for (const trace of new Set([...receipts.values()].map(r => r.trace))) query.append('trace_id', trace);
  const { actions } = await center('/api/v3/actions', query);
  for (const action of actions) {
    const d = action.details;
    if (action.type !== 'nft_transfer' || !action.success || action.finality !== 'finalized' ||
        !d?.nft_item || d.nft_item_index == null || !d.new_owner || friendly(d.new_owner) !== address) continue;
    for (const hash of action.transactions) {
      const receipt = receipts.get(hash);
      if (!receipt || receipt.trace !== action.trace_id || receipt.source !== friendly(d.nft_item)) continue;
      receipt.item.nft = {
        address: parseAddress(d.nft_item).toString({ testOnly: testnet }),
        owner_address: address, index: d.nft_item_index,
        collection_address: d.nft_collection ? parseAddress(d.nft_collection).toString({ testOnly: testnet }) : null
      };
    }
  }
}

export async function history({ address, offset, limit, inbound, outbound, ids, hashes }) {
  const items = [];
  const receipts = new Map();
  function add(tx, item) {
    items.push(item);
    if (item.incoming && !item.failed && !item.nft && tx.trace_id && tx.in_msg.opcode === '0x05138d91')
      receipts.set(tx.hash, { item, trace: tx.trace_id, source: friendly(tx.in_msg.source) });
  }
  let next;
  const only = inbound !== outbound;
  if (ids || hashes) {
    for (const value of new Set(ids || hashes)) {
      const hash = ids ? value.replace(/^\d{1,20}:/, '') : value;
      if (!/^(?:[0-9a-f]{64}|[a-z0-9+/_-]{43}=?)$/i.test(hash)) fail();
      const response = hashes
        ? await center('/api/v3/transactionsByMessage', { msg_hash: hash })
        : await center('/api/v3/transactions', { hash, account: address });
      for (const tx of response.transactions) {
        if (friendly(tx.account) !== address || items.some(i => i.hash === tx.hash)) continue;
        const item = transaction(tx);
        if (!ids || !value.includes(':') || value === item.id) add(tx, item);
      }
    }
  } else {
    // Use a raw transaction cursor even when direction filters discard rows.
    const pageSize = only ? Math.max(limit, 50) : limit;
    for (let page = 0; page < 5; page++) {
      const response = await center('/api/v3/transactions', { account: address, offset, limit: pageSize, sort: 'desc' });
      for (const tx of response.transactions) {
        offset++;
        const item = transaction(tx);
        if (!only || item.incoming === inbound) add(tx, item);
        if (items.length === limit) break;
      }
      if (items.length === limit || page === 4 && response.transactions.length === pageSize) {
        next = String(offset);
        break;
      }
      if (response.transactions.length < pageSize) break;
    }
  }
  await attachReceipts(address, receipts);
  return { items, next };
}
