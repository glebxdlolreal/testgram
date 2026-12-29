import { friendly, proxy } from './chain.mjs';

// Anonymous TON Center has REST quota but no native streaming connections.
// Share one poll across the Android wallet subscriptions. Only publish indexed
// (finalized) data; never synthesize pending transactions or invalidations.
const clients = new Map();
let running = false;
function send(ws, event) {
  if (ws.bufferedAmount > 1048576) return ws.terminate();
  if (ws.readyState === ws.OPEN) ws.send(JSON.stringify(event));
}

async function poll() {
  if (!clients.size) { running = false; return; }
  running = true;
  const batch = new Map(clients);
  try {
    const query = new URLSearchParams({ include_boc: 'false', limit: '50' });
    for (const { address } of batch.values()) query.append('address', address);
    const { accounts } = await proxy({ endpoint: '/api/v3/accountStates', query });
    const index = new Map(accounts.map(s => [friendly(s.address), s]));
    for (const [ws, sub] of batch) {
      if (clients.get(ws) !== sub) continue;
      const state = index.get(sub.address);
      if (!state) {
        // Never funded: start the cursor at genesis. Do not reset it on an
        // incomplete index response after a transaction has already appeared.
        sub.lt ??= 0n;
        continue;
      }
      const lt = BigInt(state.last_transaction_lt);
      if (sub.lt !== undefined && lt <= sub.lt) continue;
      if (sub.lt !== undefined && sub.types.includes('transactions')) {
        const result = await proxy({ endpoint: '/api/v3/transactions', query: new URLSearchParams({
          account: sub.address, start_lt: String(sub.lt + 1n), end_lt: String(lt), sort: 'asc', limit: '50'
        }) });
        if (clients.get(ws) !== sub) continue;
        const rows = result.transactions.filter(tx => friendly(tx.account) === sub.address &&
          BigInt(tx.lt) > sub.lt && BigInt(tx.lt) <= lt);
        if (!rows.length) continue; // The transaction index may lag account states.
        send(ws, { type: 'transactions', finality: 'finalized', transactions: rows,
          address_book: sub.include_address_book ? result.address_book : undefined });
        sub.lt = BigInt(rows.at(-1).lt);
        if (sub.lt < lt) continue;
      }
      if (sub.types.includes('account_state_change'))
        send(ws, { type: 'account_state_change', finality: 'finalized', account: state.address, state });
      sub.lt = lt;
    }
  } catch {
    for (const [ws, sub] of batch) if (clients.get(ws) === sub) ws.close(1013, 'Index unavailable');
  }
  setTimeout(poll, 6000).unref();
}

export function subscribe(ws) {
  ws.on('error', () => ws.terminate());
  ws.on('close', () => clients.delete(ws));
  ws.on('message', data => {
    let id;
    try {
      const req = JSON.parse(data.toString());
      id = req.id;
      if (req.operation === 'ping') return send(ws, { status: 'pong', id });
      if (req.operation === 'unsubscribe') {
        clients.delete(ws);
        return send(ws, { status: 'unsubscribed', id });
      }
      if (req.operation !== 'subscribe' || !Array.isArray(req.addresses) || req.addresses.length !== 1 ||
          !Array.isArray(req.types) || !req.types.length ||
          !req.types.every(t => ['transactions', 'account_state_change'].includes(t)))
        throw Error();
      if (!clients.has(ws) && clients.size >= 50) return ws.close(1013, 'Subscription limit');
      clients.set(ws, { address: friendly(req.addresses[0]), types: req.types, include_address_book: req.include_address_book });
      send(ws, { status: 'subscribed', id });
      if (!running) void poll();
    } catch {
      send(ws, { status: 'error', id, error: 'Invalid or unsupported subscription' });
    }
  });
}
