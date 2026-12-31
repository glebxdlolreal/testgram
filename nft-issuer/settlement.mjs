import { Address, internal } from '@ton/core';
import { collection, testAddress, transferBody } from './contracts.mjs';

export async function settle(context, action, giftId, num, destination, operation, title) {
  const { config, issuer, verify, depositReceipt, journal, publishMetadata, broadcast } = context;
  const network = context.network || 'testnet';
  const series = context.resolveSeries ? await context.resolveSeries(giftId) : collection(issuer, config.base, giftId);
  const item = num ? series.item(num) : null;
  const target = testAddress((item || series).address, network);
  const result = { giftId, collection: testAddress(series.address, network), ...(item && { num, item: target }) };
  if (action === 'address') return result;
  if (action === 'status') return { ...result, chain: await verify(series, item, num, network) };
  if (!context.enabled || !((action === 'deploy' && !num) ||
      (['mint', 'withdraw', 'deposit', 'receipt', 'owned'].includes(action) && num && destination)))
    throw Error('Issuer is disabled or the operation arguments are invalid');
  const recipient = item ? Address.parse(destination) : issuer;
  if (item && Address.parseFriendly(destination).isTestOnly !== (network === 'testnet')) throw Error(network + ' address required');
  if (item && recipient.equals(issuer)) throw Error('Issuer cannot be a withdrawal recipient');
  if (item && action !== 'mint' && action !== 'owned' && !/^[1-9][0-9]{0,18}$/.test(operation))
    throw Error('Invalid operation');
  if (item && recipient.workChain !== 0) throw Error('Recipient outside basechain');
  // Serialized by the private socket queue. The deploy path checks StateInit
  // against the live account first and reuses the journal after a restart.
  if (action === 'withdraw') await settle(context, 'deploy', giftId, null, null, null, title);
  if (action === 'mint' && !await verify(series, null, null, network)) throw Error('Deploy collection first');
  if (['deposit', 'receipt', 'owned'].includes(action)) {
    const chain = await verify(series, item, num, network);
    if (!chain) throw Error('Item not minted');
    const owned = chain.owner === testAddress(recipient, network);
    if (action === 'owned') return { ...result, owned };
    const body = transferBody(BigInt(operation), recipient, issuer, 1000000n);
    if (action === 'receipt') {
      const tx = chain.owner === testAddress(issuer, network) && await depositReceipt(item.address, recipient, body, network);
      return { ...result, tx: tx || null };
    }
    if (!owned) throw Error('Not owner');
    return { ...result, amount: 50000000, payload: body.toBoc().toString('base64') };
  }
  const sending = action === 'withdraw';
  const key = sending ? target + ':' + operation : target;
  const mintKey = key + ':mint';
  const owner = testAddress(recipient, network);
  const issuerAddress = testAddress(issuer, network);
  // Both phases are bound to the same withdrawal destination across restarts.
  if (sending) journal.hasSigned(mintKey, owner);
  let release = false;
  const confirmed = async () => {
    const chain = await verify(series, item, num, network);
    if (!chain) return;
    if (sending && chain.owner === issuerAddress) {
      journal.confirm(mintKey, chain.tx);
      release = true;
      return;
    }
    if (item && chain.owner !== owner) throw Error('Item already belongs to another address');
    journal.confirm(key, chain.tx);
    return { ...result, chain };
  };
  const existing = await confirmed();
  if (existing) return existing;
  if (!release) await publishMetadata(config, series, giftId, num, title);
  // Initializing a reference item only stores its owner. Mint to the issuer first;
  // only a TEP-62 transfer with a positive forward amount notifies the wallet.
  // A pre-upgrade signed direct mint must still replay under its original key.
  if (sending && !release && !journal.hasSigned(key, owner)) {
    await broadcast({ key: mintKey, recipient: owner, message: item.mint(issuer, BigInt(num)), result,
      confirmed: async () => {
        const chain = await verify(series, item, num, network);
        if (!chain) return;
        if (chain.owner !== issuerAddress) throw Error('Unexpected mint owner');
        journal.confirm(mintKey, chain.tx);
        return chain;
      } });
    release = true;
  }
  const message = release
    ? internal({ to: item.address, value: 50000000n, body: transferBody(BigInt(operation), issuer, recipient, 1000000n) })
    : item ? item.mint(recipient, BigInt(num)) : series.deploy();
  return broadcast({ key, recipient: owner, message, result, confirmed });
}
